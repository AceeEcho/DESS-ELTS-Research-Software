"""Unit and loopback checks for the ELTS turret listener.

These are software checks only. They prove the listener speaks the development
protocol and fails closed; they cannot prove physical light behavior, E-stop
operation, timing, or hardware compatibility.
"""
from __future__ import annotations

import json
import socket
import threading
import unittest

from elts_listener import (
    PROTOCOL_VERSION,
    TICKS_PER_SECOND,
    LedPermissionOutput,
    ProtocolError,
    Safeguards,
    TurretController,
    command_fingerprint,
    decode_command,
    encode_message,
    handle_client,
)


class FakeClock:
    def __init__(self):
        self.ticks = 0

    def __call__(self):
        return self.ticks

    def advance_seconds(self, seconds):
        self.ticks += int(seconds * TICKS_PER_SECOND)
        return self.ticks


class RecordingOutput(LedPermissionOutput):
    def __init__(self):
        self.calls = []

    def set_permitted(self, permitted):
        self.calls.append(permitted)


class FakeSafeguards(Safeguards):
    def __init__(self, estop=False, face=False):
        self.estop = estop
        self.face = face

    def estop_latched(self):
        return self.estop

    def face_detected(self):
        return self.face


def silent_log(_event):
    pass


def make_controller(clock=None, heartbeat_seconds=3.0, guard_extra_seconds=30.0, capacity=128,
                    safeguards=None, output=None):
    clock = clock or FakeClock()
    controller = TurretController(
        now_ticks=clock,
        heartbeat_timeout_ticks=int(heartbeat_seconds * TICKS_PER_SECOND),
        maximum_on_time_extra_ticks=int(guard_extra_seconds * TICKS_PER_SECOND),
        replay_cache_capacity=capacity,
        output=output or RecordingOutput(),
        safeguards=safeguards or FakeSafeguards(),
        log=silent_log)
    return controller, clock


def command(message_type, sequence, ticks=0, **fields):
    line = {"protocolVersion": PROTOCOL_VERSION, "messageType": message_type,
            "sequence": sequence, "unityMonotonicTicks": ticks, **fields}
    return decode_command(encode_message(line))


def start_command(sequence, ticks=0, duration_ticks=TICKS_PER_SECOND):
    return command("START", sequence, ticks, participantPseudonym="synthetic-p",
                   block="1", condition="WE_MT", durationTicks=duration_ticks)


class CodecChecks(unittest.TestCase):
    def assert_protocol_error(self, line):
        with self.assertRaises(ProtocolError, msg=line):
            decode_command(line)

    def arm_line(self, **overrides):
        value = {"protocolVersion": PROTOCOL_VERSION, "messageType": "ARM",
                 "sequence": 1, "unityMonotonicTicks": 0, **overrides}
        return json.dumps(value, separators=(",", ":")) + "\n"

    def test_valid_commands_decode(self):
        decoded = command("START", 7, 123, participantPseudonym="synthetic-p", block="1",
                          condition="WE_MT", durationTicks=TICKS_PER_SECOND)
        self.assertEqual(decoded["messageType"], "START")
        self.assertEqual(decoded["sequence"], 7)
        self.assertEqual(decoded["durationTicks"], TICKS_PER_SECOND)
        decoded = command("STOP", 8, 0, reason="block_end")
        self.assertEqual(decoded["reason"], "block_end")

    def test_malformed_and_non_rfc_json_rejected(self):
        self.assert_protocol_error("{bad}\n")
        self.assert_protocol_error("{protocolVersion:\"x\"}\n")
        self.assert_protocol_error("/* c */ " + self.arm_line())
        self.assert_protocol_error(self.arm_line().replace('"', "'"))
        self.assert_protocol_error(self.arm_line()[:-2] + ",}\n")
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":01'))
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":0x1'))
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":+1'))
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":NaN'))

    def test_envelope_rules_rejected(self):
        self.assert_protocol_error("")                       # empty
        self.assert_protocol_error(self.arm_line()[:-1])     # missing LF
        self.assert_protocol_error(self.arm_line()[:-1] + "\r\n")  # CR rejected
        self.assert_protocol_error(self.arm_line() + "\n")   # second LF rejected
        self.assert_protocol_error(self.arm_line().replace("ARM", "ARM ") )  # unknown type
        self.assert_protocol_error(self.arm_line()[:-2] + " " * 4096 + "}\n")  # oversized
        self.assert_protocol_error(self.arm_line().replace(PROTOCOL_VERSION, "controller-unknown"))
        self.assert_protocol_error(json.dumps(["not", "an", "object"]) + "\n")

    def test_field_set_rules_rejected(self):
        self.assert_protocol_error(self.arm_line(target={}))                 # prohibited payload
        self.assert_protocol_error(self.arm_line().replace(',"unityMonotonicTicks":0', ""))  # missing
        duplicate = '{"protocolVersion":"development-synthetic-v1","messageType":"ARM","sequence":1,"sequence":1,"unityMonotonicTicks":0}\n'
        self.assert_protocol_error(duplicate)
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":-1'))
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":1.5'))
        self.assert_protocol_error(self.arm_line().replace('"sequence":1', '"sequence":true'))
        bad_stop = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "STOP",
                                   "sequence": 1, "unityMonotonicTicks": 0, "reason": "invalid"})
        self.assert_protocol_error(bad_stop)
        zero_duration = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "START",
                                        "sequence": 1, "unityMonotonicTicks": 0, "participantPseudonym": "p",
                                        "block": "1", "condition": "WE_MT", "durationTicks": 0})
        self.assert_protocol_error(zero_duration)

    def test_replies_and_notifications_are_not_commands(self):
        ack = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "ACK", "sequence": 1,
                              "jetsonMonotonicTicks": 0, "command": "PING", "state": "Idle",
                              "ledPermission": False})
        self.assert_protocol_error(ack)
        state = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "STATE", "sequence": 0,
                                "jetsonMonotonicTicks": 0, "state": "Idle", "ledPermission": False,
                                "faceDetected": False, "reason": "heartbeat_timeout"})
        self.assert_protocol_error(state)


class LifecycleChecks(unittest.TestCase):
    def test_start_requires_hello_and_arm(self):
        controller, _ = make_controller()
        rejected = controller.receive(start_command(0))
        self.assertEqual(rejected["messageType"], "NACK")
        self.assertEqual(rejected["error"], "invalid_state")
        self.assertFalse(controller.led_permission)
        self.assertEqual(controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))["messageType"], "ACK")
        arm = controller.receive(command("ARM", 2, 0))
        self.assertEqual(arm["state"], "Armed")
        self.assertFalse(arm["ledPermission"])

    def test_full_lifecycle_and_wire_fields(self):
        controller, _ = make_controller()
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        ack = controller.receive(start_command(3))
        self.assertEqual(ack["messageType"], "ACK")
        self.assertEqual(ack["command"], "START")
        self.assertEqual(ack["state"], "Active")
        self.assertTrue(ack["ledPermission"])
        self.assertTrue(controller.led_permission)
        self.assertEqual(set(ack), {"protocolVersion", "messageType", "sequence",
                                    "jetsonMonotonicTicks", "command", "state", "ledPermission"})
        stop = controller.receive(command("STOP", 4, 0, reason="block_end"))
        self.assertEqual(stop["state"], "Armed")
        self.assertFalse(stop["ledPermission"])
        disarm = controller.receive(command("DISARM", 5, 0))
        self.assertEqual(disarm["state"], "Idle")

    def test_permission_output_transitions(self):
        output = RecordingOutput()
        controller, _ = make_controller(output=output)
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        controller.receive(start_command(3))
        controller.receive(command("STOP", 4, 0, reason="block_end"))
        self.assertEqual(output.calls, [True, False])

    def test_replay_conflict_and_expired_sequences(self):
        controller, _ = make_controller(capacity=1)
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        start = start_command(3)
        first = controller.receive(start)
        replay = controller.receive(start)
        self.assertEqual(replay, first, "same sequence replays exactly one result")
        conflict = controller.receive(command("PING", 3, 0))
        self.assertEqual(conflict["messageType"], "NACK")
        self.assertEqual(conflict["error"], "sequence_conflict")
        hello = command("HELLO", 1, 0, applicationVersion="checks-v1")
        controller.receive(command("PING", 4, 0))  # evicts sequence 1 from the capacity-1 cache
        controller.receive(command("PING", 5, 0))
        expired = controller.receive(hello)
        self.assertEqual(expired["error"], "sequence_expired")

    def test_heartbeat_lapse_depermits_and_stale_replay_never_reports_active(self):
        controller, clock = make_controller()
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        start = start_command(3)
        controller.receive(start)
        notifications = []
        controller.set_notify(notifications.append)
        clock.advance_seconds(3)
        controller.advance()
        self.assertEqual(controller.state, "Armed")
        self.assertFalse(controller.led_permission)
        self.assertEqual(len(notifications), 1)
        self.assertEqual(notifications[0]["messageType"], "STATE")
        self.assertEqual(notifications[0]["reason"], "heartbeat_timeout")
        self.assertFalse(notifications[0]["ledPermission"])
        stale = controller.receive(start)
        self.assertEqual(stale["messageType"], "NACK")
        self.assertEqual(stale["error"], "replay_state_changed")
        self.assertNotIn("ledPermission", stale, "a NACK never carries a permission claim")

    def test_duration_guard_depermits_despite_fresh_heartbeats(self):
        controller, clock = make_controller()
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        controller.receive(start_command(3))
        notifications = []
        controller.set_notify(notifications.append)
        for sequence in range(4, 19):
            clock.advance_seconds(2)
            controller.receive(command("PING", sequence, controller._now_ticks()))
        clock.advance_seconds(1)
        controller.advance()
        self.assertEqual(controller.state, "Armed")
        self.assertFalse(controller.led_permission)
        self.assertEqual(notifications[-1]["reason"], "duration_guard")

    def test_estop_latch_cannot_be_cleared_by_commands(self):
        safeguards = FakeSafeguards()
        controller, clock = make_controller(safeguards=safeguards)
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        controller.receive(start_command(3))
        notifications = []
        controller.set_notify(notifications.append)
        safeguards.estop = True
        clock.advance_seconds(0.05)
        controller.advance()
        self.assertFalse(controller.led_permission)
        self.assertEqual(notifications[-1]["reason"], "estop_latched")
        after = controller.receive(start_command(4))
        self.assertEqual(after["messageType"], "NACK")
        self.assertEqual(after["error"], "estop_latched")
        safeguards.estop = False  # physical reset still leaves the software latch
        still = controller.receive(start_command(5))
        self.assertEqual(still["error"], "estop_latched")

    def test_reconnect_never_resumes_active(self):
        controller, _ = make_controller()
        controller.receive(command("HELLO", 1, 0, applicationVersion="checks-v1"))
        controller.receive(command("ARM", 2, 0))
        start = start_command(3)
        controller.receive(start)
        controller.connection_lost()
        self.assertEqual(controller.state, "Idle")
        self.assertFalse(controller.led_permission)
        self.assertEqual(controller.receive(start)["messageType"], "NACK")
        self.assertEqual(controller.receive(command("ARM", 4, 0))["error"], "invalid_state",
                         "a new epoch requires HELLO first")


class LoopbackChecks(unittest.TestCase):
    """Drive handle_client over a real socket pair; no ports are opened."""

    @staticmethod
    def run_server(server, controller):
        # Mirror serve()'s cleanup so a dead connection always de-permits.
        try:
            handle_client(server, controller, silent_log)
        finally:
            controller.set_notify(None)
            controller.connection_lost()
            server.close()

    def run_client(self, exchange):
        controller, _ = make_controller()
        server, client = socket.socketpair()
        transcript = []
        thread = threading.Thread(target=self.run_server, args=(server, controller), daemon=True)
        thread.start()
        try:
            client.settimeout(5)
            exchange(client, transcript)
        finally:
            client.close()
            thread.join(timeout=5)
        return controller, transcript

    @staticmethod
    def send_line(client, message_type, sequence, **fields):
        line = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": message_type,
                               "sequence": sequence, "unityMonotonicTicks": 0, **fields})
        client.sendall(line.encode("utf-8"))

    @staticmethod
    def read_line(client, buffer):
        while b"\n" not in buffer:
            data = client.recv(4096)
            if not data:
                raise AssertionError("listener closed the connection")
            buffer += data
        line, _, rest = bytes(buffer).partition(b"\n")
        buffer[:] = rest
        return json.loads(line.decode("utf-8"))

    def test_lifecycle_over_socket(self):
        buffer = bytearray()

        def exchange(client, _transcript):
            self.send_line(client, "START", 0, participantPseudonym="p", block="1",
                           condition="WE_MT", durationTicks=TICKS_PER_SECOND)
            nack = self.read_line(client, buffer)
            _transcript.append(nack)
            self.send_line(client, "HELLO", 1, applicationVersion="checks-v1")
            hello = self.read_line(client, buffer)
            self.assertEqual(hello["messageType"], "ACK")
            self.assertEqual(hello["state"], "Idle")
            self.send_line(client, "ARM", 2)
            self.assertEqual(self.read_line(client, buffer)["state"], "Armed")
            self.send_line(client, "START", 3, participantPseudonym="p", block="1",
                           condition="WE_MT", durationTicks=TICKS_PER_SECOND)
            started = self.read_line(client, buffer)
            self.assertEqual(started["state"], "Active")
            self.assertTrue(started["ledPermission"])
            self.send_line(client, "PING", 4)
            self.assertTrue(self.read_line(client, buffer)["ledPermission"])
            self.send_line(client, "STOP", 5, reason="block_end")
            self.assertFalse(self.read_line(client, buffer)["ledPermission"])
            self.send_line(client, "DISARM", 6)
            self.assertEqual(self.read_line(client, buffer)["state"], "Idle")

        controller, transcript = self.run_client(exchange)
        self.assertEqual(transcript[0]["messageType"], "NACK")
        self.assertEqual(transcript[0]["error"], "invalid_state")
        self.assertEqual(controller.state, "Idle")
        self.assertFalse(controller.led_permission)

    def test_protocol_fault_closes_connection_and_depermits(self):
        buffer = bytearray()

        def exchange(client, _transcript):
            self.send_line(client, "HELLO", 1, applicationVersion="checks-v1")
            self.read_line(client, buffer)
            self.send_line(client, "ARM", 2)
            self.read_line(client, buffer)
            self.send_line(client, "START", 3, participantPseudonym="p", block="1",
                           condition="WE_MT", durationTicks=TICKS_PER_SECOND)
            self.assertTrue(self.read_line(client, buffer)["ledPermission"])
            # A prohibited pose field is a strict-codec fault: the connection dies.
            client.sendall(b'{"protocolVersion":"development-synthetic-v1","messageType":"ARM","sequence":4,"unityMonotonicTicks":0,"headPose":{}}\n')
            with self.assertRaises(AssertionError):
                while True:
                    self.read_line(client, buffer)

        controller, _ = self.run_client(exchange)
        self.assertEqual(controller.state, "Idle")
        self.assertFalse(controller.led_permission)

    def test_replay_over_socket(self):
        buffer = bytearray()
        start_line = encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "START",
                                     "sequence": 3, "unityMonotonicTicks": 0, "participantPseudonym": "p",
                                     "block": "1", "condition": "WE_MT", "durationTicks": TICKS_PER_SECOND})

        def exchange(client, transcript):
            self.send_line(client, "HELLO", 1, applicationVersion="checks-v1")
            self.read_line(client, buffer)
            self.send_line(client, "ARM", 2)
            self.read_line(client, buffer)
            client.sendall(start_line.encode("utf-8"))
            transcript.append(self.read_line(client, buffer))
            client.sendall(start_line.encode("utf-8"))
            transcript.append(self.read_line(client, buffer))

        _, transcript = self.run_client(exchange)
        self.assertEqual(transcript[0], transcript[1], "a replayed START returns the identical reply")
        self.assertTrue(transcript[0]["ledPermission"])

    def test_fingerprint_matches_command_content(self):
        start = start_command(3)
        again = decode_command(encode_message({"protocolVersion": PROTOCOL_VERSION, "messageType": "START",
                                               "sequence": 3, "unityMonotonicTicks": 0,
                                               "participantPseudonym": "synthetic-p", "block": "1",
                                               "condition": "WE_MT", "durationTicks": TICKS_PER_SECOND}))
        self.assertEqual(command_fingerprint(start), command_fingerprint(again))
        different = start_command(4)
        self.assertNotEqual(command_fingerprint(start), command_fingerprint(different))


if __name__ == "__main__":
    unittest.main()
