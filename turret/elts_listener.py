#!/usr/bin/env python3
"""TCP receiver for the Jetson tracker v1 lifecycle protocol. Outputs are simulated."""

import argparse
from dataclasses import dataclass
import json
import re
import secrets
import socket
import time

MAX_FRAME_BYTES = 512
MAX_SEQUENCE = 2**31 - 1
GRANT_SECONDS = 0.750
LEASE_SECONDS = 1.000
POLL_SECONDS = 0.050
IDENTIFIER = re.compile(r"[0-9a-f]{32}")
BASE_FIELDS = {"v", "type", "run", "seq"}
FIELDS = {
    "HELLO": BASE_FIELDS,
    "START": BASE_FIELDS | {"epoch", "condition"},
    "HEARTBEAT": BASE_FIELDS | {"epoch"},
    "STOP": BASE_FIELDS | {"epoch"},
}


def json_bytes(message):
    return json.dumps(message, separators=(",", ":")).encode("utf-8")


def unique_fields(pairs):
    value = {}
    for key, field in pairs:
        if key in value:
            raise ValueError("duplicate JSON key")
        value[key] = field
    return value


def reject_constant(value):
    raise ValueError(f"invalid JSON constant: {value}")


def valid_id(value):
    return isinstance(value, str) and IDENTIFIER.fullmatch(value) is not None


def valid_seq(value):
    return type(value) is int and 0 <= value <= MAX_SEQUENCE


def error_reply(code, command):
    run, epoch, seq = (command.get(key) for key in ("run", "epoch", "seq"))
    return {
        "v": 1, "type": "ERROR", "code": code,
        "run": run if valid_id(run) else None,
        "epoch": epoch if command.get("type") != "HELLO" and valid_id(epoch) else None,
        "seq": seq if valid_seq(seq) else None,
    }


def decode(raw):
    """Return a command and an optional validation error with its correlation fields."""
    if raw is None or len(raw) > MAX_FRAME_BYTES or b"\r" in raw:
        return {}, "BAD_FRAME"
    try:
        command = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_fields,
                             parse_constant=reject_constant)
    except (ValueError, RecursionError):
        return {}, "BAD_FRAME"
    if not isinstance(command, dict):
        return {}, "BAD_FRAME"

    version = command.get("v")
    kind = command.get("type")
    if (type(version) is not int or not isinstance(kind, str)
            or not valid_id(command.get("run")) or not valid_seq(command.get("seq"))):
        return command, "BAD_FRAME"
    if version != 1:
        return command, "BAD_VERSION"
    if kind not in FIELDS:
        return command, "BAD_COMMAND"
    if set(command) != FIELDS[kind] or (kind != "HELLO" and not valid_id(command.get("epoch"))):
        return command, "BAD_FRAME"
    if kind == "START":
        condition = command["condition"]
        if not isinstance(condition, str):
            return command, "BAD_FRAME"
        if condition not in ("WE_FT", "WE_MT"):
            return command, "BAD_COMMAND"
    return command, None


class FrameReader:
    def __init__(self):
        self.partial = bytearray()
        self.oversized = False

    def read(self, data):
        # Keep only one bounded partial frame. An oversized frame produces
        # one error at its LF, then the following frame can be decoded normally.
        for byte in data:
            if byte == 10:
                frame = None if self.oversized else bytes(self.partial)
                self.partial.clear()
                self.oversized = False
                yield frame
            elif len(self.partial) == MAX_FRAME_BYTES:
                self.oversized = True
            elif not self.oversized:
                self.partial.append(byte)


@dataclass
class Grant:
    run: str
    epoch: str
    deadline: float
    raw: bytes
    reply: dict
    sequence: int = 0
    active: bool = False


class TrackerReceiver:
    def __init__(self, log, now=time.monotonic):
        self.log = log
        self.now = now
        self.grant = None
        self.last_stop = None

    def reset(self, reason):
        self.retire(reason)
        self.last_stop = None

    def retire(self, reason):
        if self.grant is not None and self.grant.active:
            self.log({"event": "simulated_state", "state": "IDLE", "reason": reason})
        self.grant = None

    def advance(self):
        if self.grant is not None and self.now() >= self.grant.deadline:
            self.retire("lease_expired" if self.grant.active else "grant_expired")

    def receive(self, raw):
        self.advance()
        command, error = decode(raw)
        if error is not None:
            return error_reply(error, command)
        kind, run, seq = (command[key] for key in ("type", "run", "seq"))
        if kind == "HELLO":
            return self.hello(raw, command)
        if self.last_stop is not None and raw == self.last_stop[0]:
            return self.last_stop[1]

        grant = self.grant
        if grant is None or run != grant.run or command["epoch"] != grant.epoch:
            return error_reply("STALE", command)
        if seq < grant.sequence:
            return error_reply("STALE", command)
        if seq == grant.sequence:
            if grant.active and raw == grant.raw:
                return grant.reply
            return error_reply("BAD_SEQUENCE", command)
        if kind == "STOP":
            reply = self.ack(command, grant.epoch, "IDLE")
            self.retire("stop")
            self.last_stop = raw, reply
            return reply
        if kind == "HEARTBEAT" and not grant.active:
            return error_reply("NOT_ACTIVE", command)
        if seq != grant.sequence + 1 or (kind == "START" and grant.active):
            return error_reply("BAD_SEQUENCE", command)

        if not grant.active:
            self.log({"event": "simulated_state", "state": "ACTIVE", "condition": command["condition"]})
        grant.active = True
        grant.deadline = self.now() + LEASE_SECONDS
        grant.sequence = seq
        grant.raw = raw
        grant.reply = self.ack(command, grant.epoch, "ACTIVE")
        return grant.reply

    def hello(self, raw, command):
        if command["seq"] != 0:
            return error_reply("BAD_SEQUENCE", command)
        grant = self.grant
        if grant is not None:
            if grant.active:
                return error_reply("BUSY", command)
            if grant.run == command["run"]:
                return grant.reply if raw == grant.raw else error_reply("BAD_SEQUENCE", command)
        epoch = secrets.token_hex(16)
        reply = self.ack(command, epoch, "IDLE")
        self.grant = Grant(command["run"], epoch, self.now() + GRANT_SECONDS, raw, reply)
        self.last_stop = None
        return reply

    @staticmethod
    def ack(command, epoch, state):
        return {"v": 1, "type": "ACK", "cmd": command["type"], "run": command["run"],
                "epoch": epoch, "seq": command["seq"], "state": state}


def handle_client(client, receiver, log):
    reader = FrameReader()
    client.settimeout(POLL_SECONDS)
    while True:
        receiver.advance()
        try:
            data = client.recv(4096)
        except socket.timeout:
            continue
        if not data:
            return
        for raw in reader.read(data):
            log({"event": "rx", "line": raw.decode("utf-8", errors="replace") if raw is not None else None})
            reply = receiver.receive(raw)
            client.sendall(json_bytes(reply) + b"\n")
            log({"event": "tx", "message": reply})


def serve(listener, receiver, log):
    while True:
        client, address = listener.accept()
        log({"event": "client_connected", "address": str(address)})
        try:
            with client:
                handle_client(client, receiver, log)
        except OSError as error:
            log({"event": "client_fault", "detail": type(error).__name__})
        finally:
            receiver.reset("disconnect")
            log({"event": "client_closed"})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="0.0.0.0", help="Bind address (default: 0.0.0.0)")
    parser.add_argument("--port", type=int, default=5050)
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error("--port must be 1..65535")

    def log(event):
        print(json.dumps({"monotonicNs": time.monotonic_ns(), **event}), flush=True)

    receiver = TrackerReceiver(log)
    with socket.create_server((args.host, args.port), backlog=1) as listener:
        log({"event": "listening", "host": args.host, "port": args.port, "protocol": "tracker-v1",
             "outputs": "simulated"})
        try:
            serve(listener, receiver, log)
        except KeyboardInterrupt:
            receiver.reset("shutdown")


if __name__ == "__main__":
    main()
