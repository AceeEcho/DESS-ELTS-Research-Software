"""Standalone Tracker v1 bench dashboard. Run with the Windows launcher."""

import argparse
from collections import deque
from contextlib import ExitStack, contextmanager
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
HEARTBEAT_SECONDS = 0.250  # Matches the station's TrackerSender interval.
TEST_DURATION_SECONDS = 10
MAX_REQUEST_BYTES = 2048
WEB_ROOT = Path(__file__).with_name("web")


class BenchError(Exception):
    pass


class ReceiverRejected(BenchError):
    def __init__(self, command, code):
        super().__init__(f"{command} was rejected by the receiver ({code}).")
        self.code = code


def jetson_ports():
    try:
        from serial.tools.list_ports import comports
    except ImportError:
        return []
    return sorted(port.device for port in comports() if (port.vid, port.pid) == JETSON_USB_ID)


def settings_for(data):
    if not isinstance(data, dict):
        raise ValueError("Choose a connection and test.")
    transport = data.get("transport")
    if transport not in ("usb", "tcp"):
        raise ValueError("Choose a connection.")
    if transport == "usb":
        port = data.get("port")
        if not isinstance(port, str) or not re.fullmatch(r"COM[1-9][0-9]{0,4}", port):
            raise ValueError("Select a detected Jetson COM port.")
        return {"transport": transport, "port": port}
    host, port = data.get("host"), data.get("port")
    if not isinstance(host, str) or not re.fullmatch(r"[A-Za-z0-9.-]{1,253}", host):
        raise ValueError("Enter a hostname or IPv4 address.")
    if type(port) is not int or not 1 <= port <= 65535:
        raise ValueError("Enter a TCP port from 1 to 65535.")
    return {"transport": transport, "host": host, "port": port}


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
                    raise OSError("The Jetson serial write was incomplete.")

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
                raise ConnectionError("The TCP receiver closed the connection.")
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
        self.last_command = None

    def command(self, kind, condition=None):
        # A second explicit STOP can recover a lost ACK using the same frame.
        if kind != "STOP" or self.last_command is None or self.last_command["type"] != "STOP":
            self.seq += 1
            command = {"v": 1, "type": kind, "run": self.run, "seq": self.seq}
            if self.epoch is not None:
                command["epoch"] = self.epoch
            if condition is not None:
                command["condition"] = condition
            self.last_command = command
        command = self.last_command
        frame = json_bytes(command) + b"\n"
        for attempt in range(2):
            started = time.monotonic()
            self.send(frame)
            self.record("TX", kind if attempt == 0 else f"{kind} retry", command)
            while time.monotonic() - started < ACK_SECONDS:
                for raw in self.frames.read(self.read()):
                    elapsed = (time.monotonic() - started) * 1000
                    reply = self.parse_reply(raw)
                    result = self.match_reply(kind, reply) if elapsed < ACK_SECONDS * 1000 else None
                    self.record("RX", result or "Ignored reply",
                                reply if reply is not None else self.display_raw(raw), round(elapsed, 1))
                    if result == "Rejected":
                        raise ReceiverRejected(kind, reply["code"])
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
    def __init__(self, duration_seconds=TEST_DURATION_SECONDS):
        self.lock = threading.RLock()
        self.connection = ExitStack()
        self.io = None
        self.exchange = None
        self.session = "idle"
        self.events = deque(maxlen=120)
        self.phase = "ready"
        self.message = "Choose the Jetson connection and connect."
        self.endpoint = None
        self.duration_seconds = duration_seconds
        self.run_cancel = None

    def status(self):
        with self.lock:
            return {"phase": self.phase, "message": self.message, "endpoint": self.endpoint,
                    "session": self.session, "durationSeconds": self.duration_seconds,
                    "running": self.run_cancel is not None, "events": list(self.events)}

    def record(self, direction, label, frame, elapsed=None):
        with self.lock:
            self.events.append({"time": datetime.now(timezone.utc).isoformat(timespec="milliseconds"),
                                "direction": direction, "label": label, "frame": frame, "elapsedMs": elapsed})

    def connect(self, settings):
        with self.lock:
            if self.io is not None:
                raise BenchError("Disconnect before opening another connection.")
            try:
                self.io = self.connection.enter_context(open_link(settings))
            except (OSError, BenchError) as error:
                self.phase = "failed"
                self.message = str(error)
                return
            self.events.clear()
            self.endpoint = settings
            self.phase = "ready"
            self.message = "Connection open. Start a test when ready."

    def disconnect(self):
        with self.lock:
            if self.run_cancel is not None:
                self.stop_test()
                if self.phase == "failed":
                    self.close_link()
                    return
            self.close_link()
            self.phase = "ready"
            self.message = "Connection closed."

    def close_link(self):
        self.cancel_test()
        self.io = self.endpoint = self.exchange = None
        self.session = "idle"
        self.connection.close()

    def cancel_test(self):
        if self.run_cancel is not None:
            self.run_cancel.set()
            self.run_cancel = None

    def start_test(self, data):
        if not isinstance(data, dict):
            raise ValueError("Choose a WE condition.")
        with self.lock:
            if self.run_cancel is not None:
                raise BenchError("The test is already running.")
            started = time.monotonic()
            self.send_command({**data, "command": "START"})
            if self.phase != "passed":
                # An unacknowledged START may have reached the receiver.
                if self.exchange and self.exchange.last_command["type"] == "START":
                    self.stop_after_failure(self.message)
                return
            cancel = self.run_cancel = threading.Event()
            self.phase = "running"
            self.message = "Receiver reports ACTIVE. Sending heartbeats."
            threading.Thread(target=self.maintain_test, args=(cancel, started), daemon=True).start()

    def maintain_test(self, cancel, started):
        deadline = started + self.duration_seconds
        due = started + HEARTBEAT_SECONDS
        while not cancel.wait(max(0, min(due, deadline) - time.monotonic())):
            with self.lock:
                if self.run_cancel is not cancel:
                    return
                now = time.monotonic()
                if now >= deadline:
                    self.stop_test()
                    return
                try:
                    self.exchange.command("HEARTBEAT")
                except OSError as error:
                    self.close_link()
                    self.phase = "failed"
                    self.message = f"Connection lost during the test. {error}"
                    return
                except BenchError as error:
                    self.stop_after_failure(str(error))
                    return
                due = now + HEARTBEAT_SECONDS

    def stop_after_failure(self, message):
        self.stop_test()
        self.message = f"{message} {self.message}"
        self.phase = "failed"

    def stop_test(self):
        with self.lock:
            self.cancel_test()
            self.send_command({"command": "STOP"})

    def send_command(self, data):
        if not isinstance(data, dict) or data.get("command") not in ("HELLO", "START", "HEARTBEAT", "STOP"):
            raise ValueError("Choose a Tracker v1 command.")
        kind = data["command"]
        condition = None
        if kind == "START":
            condition = data.get("condition")
            if condition not in ("WE_FT", "WE_MT"):
                raise ValueError("Choose a WE condition.")
            if data.get("outputsIsolated") is not True:
                raise ValueError("Confirm the apparatus outputs are isolated before sending START.")
        with self.lock:
            if self.io is None:
                raise BenchError("Connect to the receiver first.")
            try:
                self.exchange_command(kind, condition)
            except OSError as error:
                self.close_link()
                self.phase = "failed"
                self.message = f"{kind} exchange failed. {error}"
                return
            except BenchError as error:
                if kind != "HELLO":
                    self.session = "uncertain"
                self.phase = "failed"
                self.message = str(error)
                return
            self.phase = "passed"
            if kind == "HELLO":
                self.message = "HELLO acknowledged. Receiver reports IDLE and granted a run."
            elif kind == "STOP":
                self.session = "idle"
                self.message = "STOP acknowledged. Receiver reports IDLE."
            else:
                self.session = "active"
                self.message = f"{kind} acknowledged. Receiver reports ACTIVE."

    def open_grant(self):
        exchange = TrackerExchange(*self.io, self.record)
        exchange.command("HELLO")
        self.exchange = exchange
        self.session = "granted"

    def exchange_command(self, kind, condition):
        if kind in ("HELLO", "START") or self.exchange is None:
            # Negotiate immediately before START so the operator never has to
            # type a command during the receiver's short grant window.
            self.open_grant()
        if kind == "HELLO":
            return
        try:
            self.exchange.command(kind, condition)
        except ReceiverRejected as error:
            if kind != "STOP" or error.code != "STALE":
                raise
            # An expired run cannot acknowledge STOP. Get a new idle grant
            # and retire it to confirm IDLE through the normal protocol.
            self.open_grant()
            self.exchange.command("STOP")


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
            if self.path == "/api/connect":
                self.server.bench.connect(settings_for(data))
            elif self.path == "/api/start":
                self.server.bench.start_test(data)
            elif self.path == "/api/stop":
                self.server.bench.stop_test()
            elif self.path == "/api/disconnect":
                self.server.bench.disconnect()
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
            pass
        finally:
            server.bench.disconnect()


if __name__ == "__main__":
    main()
