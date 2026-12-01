"""Standalone Tracker v1 bench dashboard. Run with the Windows launcher."""

import argparse
from collections import deque
from contextlib import contextmanager
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import re
import secrets
import socket
import threading
import time
import webbrowser

from turret.elts_listener import FrameReader, json_bytes, reject_constant, unique_fields, valid_id, valid_seq


JETSON_USB_ID = (0x0955, 0x7020)
IO_POLL_SECONDS = 0.020
ACK_SECONDS = 0.100
HEARTBEAT_SECONDS = 0.250
CYCLE_SECONDS = 1.0
MAX_REQUEST_BYTES = 2048
WEB_ROOT = Path(__file__).with_name("web")


class BenchError(Exception):
    pass


def jetson_ports():
    try:
        from serial.tools.list_ports import comports
    except ImportError:
        return []
    return sorted(port.device for port in comports() if (port.vid, port.pid) == JETSON_USB_ID)


def settings_for(data):
    if not isinstance(data, dict):
        raise ValueError("Choose a connection and test.")
    mode, transport = data.get("mode"), data.get("transport")
    if mode not in ("probe", "cycle") or transport not in ("usb", "tcp"):
        raise ValueError("Choose a connection and test.")
    condition = data.get("condition")
    if mode == "cycle" and condition not in ("WE_FT", "WE_MT"):
        raise ValueError("Choose a WE condition.")
    if mode == "cycle" and data.get("outputsIsolated") is not True:
        raise ValueError("Confirm the apparatus outputs are isolated before sending START.")
    if transport == "usb":
        port = data.get("port")
        if not isinstance(port, str) or not re.fullmatch(r"COM[1-9][0-9]{0,4}", port):
            raise ValueError("Select a detected Jetson COM port.")
        return {"mode": mode, "transport": transport, "port": port, "condition": condition}
    host, port = data.get("host"), data.get("port")
    if not isinstance(host, str) or not re.fullmatch(r"[A-Za-z0-9.-]{1,253}", host):
        raise ValueError("Enter a hostname or IPv4 address.")
    if type(port) is not int or not 1 <= port <= 65535:
        raise ValueError("Enter a TCP port from 1 to 65535.")
    return {"mode": mode, "transport": transport, "host": host, "port": port, "condition": condition}


@contextmanager
def open_link(settings):
    if settings["transport"] == "usb":
        if settings["port"] not in jetson_ports():
            raise BenchError("The selected Jetson USB device is unavailable. Connect it and refresh the port list.")
        import serial

        with serial.Serial(settings["port"], baudrate=115200, bytesize=8, parity="N", stopbits=1,
                           timeout=IO_POLL_SECONDS, write_timeout=IO_POLL_SECONDS) as link:
            if settings["port"] not in jetson_ports():
                raise BenchError("The selected Jetson COM port changed while it was opening.")
            link.reset_input_buffer()

            def send(data):
                if link.write(data) != len(data):
                    raise BenchError("The Jetson serial write was incomplete.")

            yield send, lambda: link.read(min(1024, link.in_waiting) or 1)
        return

    with socket.create_connection((settings["host"], settings["port"]), timeout=3) as link:
        link.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        link.settimeout(IO_POLL_SECONDS)

        def read():
            try:
                data = link.recv(1024)
            except TimeoutError:
                return b""
            if not data:
                raise BenchError("The TCP receiver closed the connection.")
            return data

        yield link.sendall, read


class TrackerExchange:
    def __init__(self, send, read, record):
        self.send = send
        self.read = read
        self.record = record
        self.frames = FrameReader()
        self.run = secrets.token_hex(16)
        self.epoch = None
        self.seq = -1

    def command(self, kind, condition=None):
        self.seq += 1
        command = {"v": 1, "type": kind, "run": self.run, "seq": self.seq}
        if self.epoch is not None:
            command["epoch"] = self.epoch
        if condition is not None:
            command["condition"] = condition
        frame = json_bytes(command) + b"\n"
        for attempt in (1, 2):
            started = time.monotonic()
            self.send(frame)
            self.record("TX", kind if attempt == 1 else kind + " retry", command)
            while time.monotonic() - started < ACK_SECONDS:
                for raw in self.frames.read(self.read()):
                    elapsed = (time.monotonic() - started) * 1000
                    reply = self.parse_reply(raw)
                    result = self.match_reply(kind, reply) if elapsed < ACK_SECONDS * 1000 else None
                    self.record("RX", result or "Ignored reply",
                                reply if reply is not None else self.display_raw(raw), round(elapsed, 1))
                    if result == "Rejected":
                        raise BenchError(f"{kind} was rejected by the receiver ({reply['code']}).")
                    if result == "Verified ACK":
                        if kind == "HELLO":
                            self.epoch = reply["epoch"]
                        return
        raise BenchError(f"{kind} did not receive a matching ACK after two attempts.")

    @staticmethod
    def parse_reply(raw):
        if raw is None or b"\r" in raw:
            return None
        try:
            value = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_fields,
                               parse_constant=reject_constant, parse_float=reject_constant)
            return value if isinstance(value, dict) else None
        except (ValueError, RecursionError):
            return None

    @staticmethod
    def display_raw(raw):
        return "(oversized reply)" if raw is None else raw.decode("utf-8", errors="replace")

    def match_reply(self, kind, reply):
        if (reply is None or type(reply.get("v")) is not int or reply["v"] != 1
                or reply.get("run") != self.run or not valid_seq(reply.get("seq")) or reply["seq"] != self.seq):
            return None
        if (set(reply) == {"v", "type", "code", "run", "epoch", "seq"} and reply["type"] == "ERROR"
                and reply["epoch"] == self.epoch and isinstance(reply["code"], str) and reply["code"]):
            return "Rejected"
        if set(reply) != {"v", "type", "cmd", "run", "epoch", "seq", "state"}:
            return None
        expected_state = "IDLE" if kind in ("HELLO", "STOP") else "ACTIVE"
        if (reply["type"] == "ACK" and reply["cmd"] == kind and reply["state"] == expected_state
                and valid_id(reply["epoch"]) and (kind == "HELLO" or reply["epoch"] == self.epoch)):
            return "Verified ACK"
        return None


class Bench:
    def __init__(self):
        self.lock = threading.Lock()
        self.cancel = threading.Event()
        self.worker = None
        self.events = deque(maxlen=120)
        self.phase = "ready"
        self.message = "Choose the Jetson connection and verify the link."
        self.test = None

    def status(self):
        with self.lock:
            return {"phase": self.phase, "message": self.message, "test": self.test, "events": list(self.events)}

    def record(self, direction, label, frame, elapsed=None):
        with self.lock:
            self.events.append({"time": datetime.now(timezone.utc).isoformat(timespec="milliseconds"),
                                "direction": direction, "label": label, "frame": frame, "elapsedMs": elapsed})

    def start(self, settings):
        with self.lock:
            if self.phase == "running":
                raise BenchError("A test is already running.")
            self.events.clear()
            self.cancel.clear()
            self.test = settings
            self.phase = "running"
            self.message = "Opening the selected connection."
            self.worker = threading.Thread(target=self.run, args=(settings,), daemon=True)
            self.worker.start()

    def stop(self):
        with self.lock:
            if self.phase == "running":
                self.cancel.set()
                self.message = "Stopping the test."

    def run(self, settings):
        try:
            sent_hello = False
            with open_link(settings) as (send, read):
                if not self.cancel.is_set():
                    exchange = TrackerExchange(send, read, self.record)
                    exchange.command("HELLO")
                    sent_hello = True
                    if settings["mode"] == "cycle":
                        self.cycle(exchange, settings["condition"])
            if self.cancel.is_set():
                message = "Test stopped. Receiver acknowledged IDLE." if sent_hello else "Stopped before sending commands."
                self.finish("stopped", message)
            elif settings["mode"] == "probe":
                self.finish("passed", "HELLO acknowledged. The receiver reports IDLE.")
            else:
                self.finish("passed", "Lifecycle verified. The receiver acknowledged STOP and returned to IDLE.")
        except (OSError, BenchError) as error:
            self.finish("failed", str(error))

    def cycle(self, exchange, condition):
        failure = None
        try:
            # Keep the automatic test bounded and use the timing from Tracker v1.
            if not self.cancel.is_set():
                started = time.monotonic()
                exchange.command("START", condition)
                for step in range(1, round(CYCLE_SECONDS / HEARTBEAT_SECONDS)):
                    if self.wait_until(started + step * HEARTBEAT_SECONDS):
                        break
                    exchange.command("HEARTBEAT")
                self.wait_until(started + CYCLE_SECONDS)
        except (OSError, BenchError) as error:
            failure = str(error)
        try:
            exchange.command("STOP")
        except (OSError, BenchError) as error:
            prefix = f"{failure} " if failure else ""
            raise BenchError(f"{prefix}The receiver did not confirm STOP. {error}") from error
        if failure:
            raise BenchError(f"{failure} The receiver acknowledged STOP.")

    def wait_until(self, deadline):
        return self.cancel.wait(max(0.0, deadline - time.monotonic()))

    def finish(self, phase, message):
        with self.lock:
            self.phase = phase
            self.message = message


class DashboardHandler(BaseHTTPRequestHandler):
    FILES = {"/": ("index.html", "text/html"), "/app.js": ("app.js", "text/javascript"),
             "/styles.css": ("styles.css", "text/css")}

    def log_message(self, *_):
        pass

    def respond(self, status, content, content_type="application/json"):
        self.send_response(status)
        self.send_header("Content-Type", content_type + "; charset=utf-8")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Security-Policy", "default-src 'self'; object-src 'none'; frame-ancestors 'none'")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Length", str(len(content)))
        self.end_headers()
        self.wfile.write(content)

    def status_json(self, status, data):
        self.respond(status, json_bytes(data))

    def expected_host(self):
        return f"127.0.0.1:{self.server.server_port}"

    def do_GET(self):
        if self.headers.get("Host") != self.expected_host():
            self.status_json(403, {"error": "Open the dashboard from the launcher."})
        elif self.path in self.FILES:
            filename, content_type = self.FILES[self.path]
            self.respond(200, (WEB_ROOT / filename).read_bytes(), content_type)
        elif self.path == "/api/status":
            self.status_json(200, self.server.bench.status())
        elif self.path == "/api/ports":
            self.status_json(200, {"ports": jetson_ports()})
        else:
            self.status_json(404, {"error": "Page not found."})

    def do_POST(self):
        if (self.headers.get("Host") != self.expected_host()
                or self.headers.get("Origin") != f"http://{self.expected_host()}"
                or self.headers.get_content_type() != "application/json"):
            self.status_json(403, {"error": "Send commands from the local dashboard."})
            return
        try:
            size = int(self.headers.get("Content-Length", "0"))
            if not 0 < size <= MAX_REQUEST_BYTES:
                raise ValueError("Request size is invalid.")
            data = json.loads(self.rfile.read(size))
            if self.path == "/api/run":
                self.server.bench.start(settings_for(data))
            elif self.path == "/api/stop":
                self.server.bench.stop()
            else:
                self.status_json(404, {"error": "Action not found."})
                return
            self.status_json(200, self.server.bench.status())
        except ValueError as error:
            self.status_json(400, {"error": str(error)})
        except BenchError as error:
            self.status_json(409, {"error": str(error)})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--no-browser", action="store_true", help="Print the local URL without opening a browser.")
    args = parser.parse_args()
    with ThreadingHTTPServer(("127.0.0.1", 0), DashboardHandler) as server:
        server.bench = Bench()
        url = f"http://127.0.0.1:{server.server_port}"
        print(f"ELTS Tracker Bench is running at {url}. Press Ctrl+C to close.", flush=True)
        if not args.no_browser:
            webbrowser.open(url)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            server.bench.stop()
            if server.bench.worker is not None:
                server.bench.worker.join(timeout=4)


if __name__ == "__main__":
    main()
