#!/usr/bin/env python3
"""ELTS turret listener: the device-side endpoint for the development link.

Runs on the turret controller (Jetson) and speaks the repository's
development-synthetic-v1 protocol: strict newline-delimited JSON over TCP,
lifecycle commands only (HELLO, ARM, DISARM, START, STOP, PING, STATUS). The
wire format is defined by schemas/protocol/elts-development-synthetic-v1.schema.json
and mirrors the in-process fixture in unity/Assets/ELTS/Elts/SimulatedEltsLink.cs
so the same session software can drive either endpoint.

Point ELTS at this listener by setting config/local.json "eltsEndpoint" to
"tcp://<this-host>:<port>" (default port 5050), then stage and start normally.

Safety boundaries (docs/safety/README.md) are preserved here:

- The protocol cannot carry head/weapon poses, world targets, turret angles or
  individual LED commands. The strict decoder rejects any such field.
- LED permission is an in-memory Boolean passed to LedPermissionOutput, whose
  default implementation drives nothing. Connecting a physical output is
  apparatus-owner work gated on physical acceptance and bench evidence.
- The hardwired, normally closed physical E-stop chain stays authoritative and
  independent of this software. Safeguards.estop_latched() is the software
  observation point; a latched E-stop can never be cleared by a wire command.
- Heartbeat and maximum-on-time defaults are fixture values, not approved
  exposure limits (D-13 remains pending).

Every received line, sent line, and state transition is logged as JSON so the
listener's evidence can be aligned with the session recording's EltsCommand /
EltsAck / EltsState events.
"""
from __future__ import annotations

import argparse
import json
import socket
import sys
import time
from collections import OrderedDict
from datetime import datetime, timezone

PROTOCOL_VERSION = "development-synthetic-v1"
MAX_LINE_CHARACTERS = 4096
TICKS_PER_SECOND = 10_000_000  # TimeSpan ticks (100 ns), matching the Unity codec
POLL_INTERVAL_SECONDS = 0.05   # safeguard/timeout polling cadence while a client is connected

# Fixture defaults, not approved safety values (see module docstring).
DEFAULT_HEARTBEAT_SECONDS = 3.0
DEFAULT_MAXIMUM_ON_EXTRA_SECONDS = 30.0
DEFAULT_REPLAY_CACHE_CAPACITY = 128

STOP_REASONS = {"block_end", "abort", "operator"}
_ENVELOPE = {"protocolVersion", "messageType", "sequence", "unityMonotonicTicks"}
COMMAND_FIELDS = {
    "HELLO": _ENVELOPE | {"applicationVersion"},
    "ARM": _ENVELOPE,
    "DISARM": _ENVELOPE,
    "PING": _ENVELOPE,
    "STATUS": _ENVELOPE,
    "START": _ENVELOPE | {"participantPseudonym", "block", "condition", "durationTicks"},
    "STOP": _ENVELOPE | {"reason"},
}
# Canonical field order shared with EltsCodec.Encode, used for replay fingerprints.
COMMAND_FIELD_ORDER = ("protocolVersion", "messageType", "sequence", "unityMonotonicTicks",
                       "applicationVersion", "participantPseudonym", "block", "condition",
                       "durationTicks", "reason")


def monotonic_ticks() -> int:
    """Local monotonic TimeSpan ticks (100 ns). Never UTC, never wall clock."""
    return time.monotonic_ns() // 100


class ProtocolError(ValueError):
    """A wire line violated the strict codec. The connection must close."""


def _no_duplicates(pairs):
    value = {}
    for key, item in pairs:
        if key in value:
            raise ProtocolError(f"Duplicate JSON field: {key}")
        value[key] = item
    return value


def _reject_constant(value):
    raise ProtocolError(f"Non-finite JSON number: {value}")


def _integer(message: dict, key: str, minimum: int) -> int:
    value = message[key]
    # bool is a subclass of int; JSON true/false is never a tick or sequence.
    if isinstance(value, bool) or not isinstance(value, int) or value < minimum:
        raise ProtocolError(f"Expected integer >= {minimum}: {key}")
    return value


def _text(message: dict, key: str) -> str:
    value = message[key]
    if not isinstance(value, str) or not 1 <= len(value) <= 256:
        raise ProtocolError(f"Expected a bounded nonempty string: {key}")
    return value


def decode_command(line: str) -> dict:
    """Strictly decode one inbound command line, mirroring EltsCodec.Decode."""
    if not line or len(line) > MAX_LINE_CHARACTERS or not line.endswith("\n") \
            or line.find("\n") != len(line) - 1 or "\r" in line:
        raise ProtocolError("Protocol input must be one bounded LF-terminated JSON object.")
    try:
        value = json.loads(line, object_pairs_hook=_no_duplicates, parse_constant=_reject_constant)
    except ProtocolError:
        raise
    except (ValueError, UnicodeDecodeError) as error:
        raise ProtocolError("Malformed protocol JSON.") from error
    if not isinstance(value, dict):
        raise ProtocolError("Protocol input must be a JSON object.")
    if value.get("protocolVersion") != PROTOCOL_VERSION:
        raise ProtocolError("Unsupported protocolVersion.")
    message_type = value.get("messageType")
    if message_type not in COMMAND_FIELDS:
        # Replies and notifications travel device-to-Unity only; an inbound
        # ACK/NACK/STATE or unknown type is a protocol fault.
        raise ProtocolError("Unsupported messageType.")
    if set(value) != COMMAND_FIELDS[message_type]:
        raise ProtocolError("Unknown or missing protocol fields.")
    _integer(value, "sequence", 0)
    _integer(value, "unityMonotonicTicks", 0)
    if message_type == "HELLO":
        _text(value, "applicationVersion")
    elif message_type == "START":
        _text(value, "participantPseudonym")
        _text(value, "block")
        _text(value, "condition")
        _integer(value, "durationTicks", 1)
    elif message_type == "STOP" and value["reason"] not in STOP_REASONS:
        raise ProtocolError("Unsupported STOP reason.")
    return value


def encode_message(fields: dict) -> str:
    """Encode one outbound message line in the codec's canonical field order."""
    return json.dumps(fields, ensure_ascii=False, separators=(",", ":")) + "\n"


def command_fingerprint(command: dict) -> str:
    """Canonical command content for replay dedupe, matching EltsMessage.Fingerprint."""
    ordered = {key: command[key] for key in COMMAND_FIELD_ORDER if key in command}
    return encode_message(ordered)


class LedPermissionOutput:
    """Extension point for the apparatus's real LED-permission output.

    The development default is inert: it records the intended permission and
    drives nothing physical. Attaching a real output (the controller's
    LED-permission feedback point) is apparatus-owner work that requires the
    physical acceptance and bench evidence tracked in
    docs/operator/hardware-follow-up.md. The hardwired normally closed E-stop
    chain remains authoritative regardless of this software permission.
    """

    def set_permitted(self, permitted: bool) -> None:
        raise NotImplementedError


class LoggingLedPermissionOutput(LedPermissionOutput):
    """Inert development output: logs every intended transition, drives nothing."""

    def __init__(self, log):
        self._log = log

    def set_permitted(self, permitted: bool) -> None:
        self._log({"event": "led_permission_output", "permitted": permitted,
                   "note": "inert development output; no hardware is driven"})


class Safeguards:
    """Physical safeguard inputs owned by the apparatus, observed by software.

    Defaults describe a bench with no wired inputs. The physical E-stop is a
    hardwired normally closed chain that de-energizes independently of this
    software; wiring a software observation of it (and the face-detection
    signal) belongs to the apparatus owner after physical acceptance.
    """

    def estop_latched(self) -> bool:
        return False

    def face_detected(self) -> bool:
        return False


class TurretController:
    """Device-side state machine, mirroring SimulatedEltsController semantics.

    Idle -> Armed -> Active. LED permission is true only while Active and ends
    on STOP, heartbeat lapse, the duration-plus-guard deadline, an E-stop, or a
    connection loss. A reconnect never resumes Active and requires HELLO. The
    bounded replay cache, monotonic sequence watermark, and NACK codes
    (sequence_conflict, replay_state_changed, sequence_expired) match the
    fixture so retries behave identically on either endpoint.
    """

    def __init__(self, *, now_ticks=monotonic_ticks,
                 heartbeat_timeout_ticks=int(DEFAULT_HEARTBEAT_SECONDS * TICKS_PER_SECOND),
                 maximum_on_time_extra_ticks=int(DEFAULT_MAXIMUM_ON_EXTRA_SECONDS * TICKS_PER_SECOND),
                 replay_cache_capacity=DEFAULT_REPLAY_CACHE_CAPACITY,
                 output: LedPermissionOutput, safeguards: Safeguards, log):
        if heartbeat_timeout_ticks <= 0 or maximum_on_time_extra_ticks < 0:
            raise ValueError("Timeouts must be positive ticks.")
        if not 1 <= replay_cache_capacity <= 4096:
            raise ValueError("Replay cache capacity out of bounds.")
        self._now_ticks = now_ticks
        self._heartbeat_timeout_ticks = heartbeat_timeout_ticks
        self._maximum_on_time_extra_ticks = maximum_on_time_extra_ticks
        self._replay_cache_capacity = replay_cache_capacity
        self._output = output
        self._safeguards = safeguards
        self._log = log
        self._notify = None
        self._notification_sequence = 0
        self._state = "Idle"
        self._led_permission = False
        self._hello_complete = False
        self._software_estop_latched = False
        self._heartbeat_deadline_ticks = 0
        self._active_deadline_ticks = 0
        self._replays: OrderedDict[int, tuple[str, dict]] = OrderedDict()
        # Highest command sequence accepted in this connection epoch. The
        # bounded reply cache can forget payloads, but an old message must
        # never execute again after eviction.
        self._watermark = -1

    @property
    def state(self) -> str:
        return self._state

    @property
    def led_permission(self) -> bool:
        return self._led_permission

    def set_notify(self, notify) -> None:
        """Attach the connection's STATE-notification sender (None when closed)."""
        self._notify = notify

    def connection_lost(self) -> None:
        """De-permit and begin a new sequence epoch; never resumes Active."""
        if self._led_permission or self._state != "Idle":
            self._log({"event": "connection_lost", "state": self._state})
        self._depermit()
        self._state = "Idle"
        self._hello_complete = False
        self._replays.clear()
        self._watermark = -1

    def advance(self) -> None:
        """Poll safeguards and deadlines; de-permit before any command handling."""
        if self._estop_active():
            if not self._software_estop_latched:
                self._software_estop_latched = True
                self._log({"event": "estop_latched"})
            if self._led_permission:
                self._depermit()
                self._notify_state("estop_latched")
            return
        if not self._led_permission:
            return
        now = self._now_ticks()
        if now >= self._heartbeat_deadline_ticks:
            self._depermit()
            self._notify_state("heartbeat_timeout")
        elif now >= self._active_deadline_ticks:
            self._depermit()
            self._notify_state("duration_guard")

    def receive(self, command: dict) -> dict:
        """Process one decoded command and return the ACK/NACK to send."""
        self.advance()
        fingerprint = command_fingerprint(command)
        sequence = command["sequence"]
        stored = self._replays.get(sequence)
        if stored is not None:
            stored_fingerprint, stored_response = stored
            if stored_fingerprint != fingerprint:
                return self._nack(command, "sequence_conflict")
            # Cached ACK data records the old command outcome. It must not be
            # presented as a current permission/state after a timeout or guard.
            if stored_response["state"] != self._state or stored_response.get("ledPermission") != self._led_permission:
                return self._nack(command, "replay_state_changed")
            return stored_response
        if sequence <= self._watermark:
            return self._nack(command, "sequence_expired")
        response = self._process(command)
        self._watermark = sequence
        self._replays[sequence] = (fingerprint, response)
        while len(self._replays) > self._replay_cache_capacity:
            self._replays.popitem(last=False)
        return response

    def _process(self, command: dict) -> dict:
        message_type = command["messageType"]
        if message_type == "HELLO":
            self._hello_complete = True
            return self._ack(command)
        if message_type == "ARM":
            if not self._hello_complete or self._state != "Idle":
                return self._nack(command, "invalid_state")
            self._state = "Armed"
            return self._ack(command)
        if message_type == "DISARM":
            self._depermit()
            self._state = "Idle"
            return self._ack(command)
        if message_type == "START":
            if not self._hello_complete or self._state != "Armed" or self._estop_active():
                self._software_estop_latched = self._software_estop_latched or self._safeguards.estop_latched()
                return self._nack(command, "estop_latched" if self._estop_active() else "invalid_state")
            self._state = "Active"
            self._set_permission(True)
            now = self._now_ticks()
            self._heartbeat_deadline_ticks = now + self._heartbeat_timeout_ticks
            self._active_deadline_ticks = now + command["durationTicks"] + self._maximum_on_time_extra_ticks
            return self._ack(command)
        if message_type == "STOP":
            if self._state == "Active":
                self._depermit()
            return self._ack(command)
        if message_type == "PING":
            if self._state == "Active":
                self._heartbeat_deadline_ticks = self._now_ticks() + self._heartbeat_timeout_ticks
            return self._ack(command)
        if message_type == "STATUS":
            return self._ack(command)
        raise ProtocolError("Unsupported messageType.")  # unreachable: decode filters

    def _estop_active(self) -> bool:
        return self._software_estop_latched or self._safeguards.estop_latched()

    def _set_permission(self, permitted: bool) -> None:
        if permitted == self._led_permission:
            return
        self._led_permission = permitted
        self._output.set_permitted(permitted)

    def _depermit(self) -> None:
        self._set_permission(False)
        if self._state == "Active":
            self._state = "Armed"

    def _ack(self, command: dict) -> dict:
        return {"protocolVersion": PROTOCOL_VERSION, "messageType": "ACK", "sequence": command["sequence"],
                "jetsonMonotonicTicks": self._now_ticks(), "command": command["messageType"],
                "state": self._state, "ledPermission": self._led_permission}

    def _nack(self, command: dict, error: str) -> dict:
        return {"protocolVersion": PROTOCOL_VERSION, "messageType": "NACK", "sequence": command["sequence"],
                "jetsonMonotonicTicks": self._now_ticks(), "command": command["messageType"],
                "state": self._state, "error": error}

    def _notify_state(self, reason: str) -> None:
        """Best-effort asynchronous STATE so Unity learns of a de-permit promptly."""
        if self._notify is None:
            return
        message = {"protocolVersion": PROTOCOL_VERSION, "messageType": "STATE",
                   "sequence": self._notification_sequence, "jetsonMonotonicTicks": self._now_ticks(),
                   "state": self._state, "ledPermission": self._led_permission,
                   "faceDetected": self._safeguards.face_detected(), "reason": reason}
        self._notification_sequence += 1
        self._notify(message)


def serve(listener: socket.socket, controller: TurretController, log) -> None:
    """Accept one Unity client at a time; every client change de-permits first."""
    while True:
        client, address = listener.accept()
        log({"event": "client_connected", "address": str(address)})
        controller.connection_lost()
        try:
            handle_client(client, controller, log)
        finally:
            controller.set_notify(None)
            controller.connection_lost()
            try:
                client.close()
            except OSError:
                pass
            log({"event": "client_closed", "address": str(address)})


def handle_client(client: socket.socket, controller: TurretController, log) -> None:
    """Read strict command lines, answer them, and poll safeguards between reads."""
    def notify(message: dict) -> None:
        try:
            client.sendall(encode_message(message).encode("utf-8"))
            log({"event": "tx", "line": encode_message(message).rstrip("\n")})
        except OSError:
            pass  # The read loop detects the closed connection and de-permits.

    controller.set_notify(notify)
    client.settimeout(POLL_INTERVAL_SECONDS)
    buffer = bytearray()
    while True:
        controller.advance()  # fire heartbeat/guard/E-stop promptly, traffic or not
        try:
            data = client.recv(MAX_LINE_CHARACTERS)
        except socket.timeout:
            continue
        except OSError as error:
            log({"event": "client_read_failed", "detail": type(error).__name__})
            return
        if not data:
            log({"event": "client_disconnected"})
            return
        buffer += data
        if len(buffer) > MAX_LINE_CHARACTERS and b"\n" not in buffer:
            log({"event": "protocol_fault", "detail": "oversized partial line"})
            return
        while b"\n" in buffer:
            raw, _, rest = bytes(buffer).partition(b"\n")
            buffer = bytearray(rest)
            try:
                line = raw.decode("utf-8", errors="strict") + "\n"
                command = decode_command(line)
            except (ProtocolError, UnicodeDecodeError) as error:
                # A strict-codec fault fails closed: no NACK is formed for
                # content that cannot be trusted, and closing de-permits.
                log({"event": "protocol_fault", "detail": str(error)})
                return
            log({"event": "rx", "line": line.rstrip("\n")})
            response = controller.receive(command)
            encoded = encode_message(response)
            log({"event": "tx", "line": encoded.rstrip("\n")})
            try:
                client.sendall(encoded.encode("utf-8"))
            except OSError as error:
                log({"event": "client_write_failed", "detail": type(error).__name__})
                return


def make_log(stream=None):
    stream = stream or sys.stdout

    def log(event: dict) -> None:
        record = {"utc": datetime.now(timezone.utc).isoformat(timespec="milliseconds"),
                  "monotonicTicks": monotonic_ticks(), **event}
        print(json.dumps(record, ensure_ascii=False, separators=(",", ":")), file=stream, flush=True)

    return log


def main(argv=None) -> None:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--host", default="0.0.0.0", help="bind address (default 0.0.0.0)")
    parser.add_argument("--port", type=int, default=5050, help="TCP port (default 5050)")
    parser.add_argument("--heartbeat-seconds", type=float, default=DEFAULT_HEARTBEAT_SECONDS,
                        help="fixture heartbeat timeout (default %(default)s s; not an approved safety value)")
    parser.add_argument("--maximum-on-extra-seconds", type=float, default=DEFAULT_MAXIMUM_ON_EXTRA_SECONDS,
                        help="fixture guard added to the block duration (default %(default)s s)")
    parser.add_argument("--replay-cache-capacity", type=int, default=DEFAULT_REPLAY_CACHE_CAPACITY,
                        help="bounded replay cache entries (default %(default)s)")
    args = parser.parse_args(argv)
    if not 1 <= args.port <= 65535:
        parser.error("--port must be 1..65535")
    log = make_log()
    output = LoggingLedPermissionOutput(log)
    controller = TurretController(
        heartbeat_timeout_ticks=int(args.heartbeat_seconds * TICKS_PER_SECOND),
        maximum_on_time_extra_ticks=int(args.maximum_on_extra_seconds * TICKS_PER_SECOND),
        replay_cache_capacity=args.replay_cache_capacity,
        output=output, safeguards=Safeguards(), log=log)
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        listener.bind((args.host, args.port))
        listener.listen(1)
        log({"event": "listening", "host": args.host, "port": args.port,
             "protocol": PROTOCOL_VERSION,
             "note": "development transport; lifecycle commands only; drives no hardware"})
        try:
            serve(listener, controller, log)
        except KeyboardInterrupt:
            controller.connection_lost()
            log({"event": "shutdown"})


if __name__ == "__main__":
    main()
