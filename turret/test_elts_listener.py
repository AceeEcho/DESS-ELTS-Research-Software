import json
import socket
import threading
import unittest

from elts_listener import FrameReader, TrackerReceiver, decode, handle_client


RUN = "0123456789abcdef" * 2
OTHER_RUN = "fedcba9876543210" * 2


def frame(kind, seq, run=RUN, **fields):
    return json.dumps({"v": 1, "type": kind, "run": run, "seq": seq, **fields},
                      separators=(",", ":")).encode()


class ReceiverChecks(unittest.TestCase):
    def setUp(self):
        self.now = 0.0
        self.events = []
        self.receiver = TrackerReceiver(self.events.append, now=lambda: self.now)
        self.hello = frame("HELLO", 0)

    def grant(self):
        reply = self.receiver.receive(self.hello)
        self.assertEqual(reply, {"v": 1, "type": "ACK", "cmd": "HELLO", "run": RUN,
                                 "epoch": reply["epoch"], "seq": 0, "state": "IDLE"})
        self.assertRegex(reply["epoch"], r"^[a-f0-9]{32}$")
        return reply["epoch"]

    def start(self, epoch, condition="WE_FT"):
        return frame("START", 1, epoch=epoch, condition=condition)

    def test_exact_usb_lifecycle_and_stop_replay(self):
        for condition in ("WE_FT", "WE_MT"):
            with self.subTest(condition=condition):
                epoch = self.grant()
                for command, seq, state, fields in [
                    ("START", 1, "ACTIVE", {"condition": condition}),
                    ("HEARTBEAT", 2, "ACTIVE", {}),
                    ("STOP", 4, "IDLE", {}),
                ]:
                    raw = frame(command, seq, epoch=epoch, **fields)
                    ack = {"v": 1, "type": "ACK", "cmd": command, "run": RUN, "epoch": epoch,
                           "seq": seq, "state": state}
                    self.assertEqual(self.receiver.receive(raw), ack)
                    self.assertEqual(self.receiver.receive(raw), ack)
                self.assertEqual(self.receiver.receive(self.start(epoch))["code"], "STALE")
        self.assertEqual([event["state"] for event in self.events], ["ACTIVE", "IDLE", "ACTIVE", "IDLE"])

    def test_hello_replays_do_not_extend_grant(self):
        epoch = self.grant()
        self.now = 0.5
        self.assertEqual(self.receiver.receive(self.hello)["epoch"], epoch)
        self.now = 0.75
        self.assertEqual(self.receiver.receive(self.start(epoch))["code"], "STALE")
        self.assertNotEqual(self.grant(), epoch)

    def test_only_new_heartbeat_renews_lease(self):
        epoch = self.grant()
        start = self.start(epoch)
        self.receiver.receive(start)
        self.now = 0.5
        heartbeat = frame("HEARTBEAT", 2, epoch=epoch)
        self.assertEqual(self.receiver.receive(heartbeat)["state"], "ACTIVE")
        self.now = 1.0
        self.assertEqual(self.receiver.receive(heartbeat)["state"], "ACTIVE")
        self.assertEqual(self.receiver.receive(start)["code"], "STALE")
        self.now = 1.5
        self.assertEqual(self.receiver.receive(heartbeat)["code"], "STALE")
        self.assertEqual(self.events[-1]["reason"], "lease_expired")

    def test_invalid_sequences_conditions_and_hello_while_active(self):
        epoch = self.grant()
        self.assertEqual(self.receiver.receive(frame("HEARTBEAT", 1, epoch=epoch))["code"], "NOT_ACTIVE")
        for condition in ("NE_FT", "NE_MT", "unknown"):
            self.assertEqual(self.receiver.receive(self.start(epoch, condition))["code"], "BAD_COMMAND")
        self.assertEqual(self.receiver.receive(frame("START", 2, epoch=epoch, condition="WE_MT"))["code"],
                         "BAD_SEQUENCE")
        self.receiver.receive(self.start(epoch))
        self.assertEqual(self.receiver.receive(self.start(epoch, "WE_MT"))["code"], "BAD_SEQUENCE")
        self.assertEqual(self.receiver.receive(frame("HELLO", 0, run=OTHER_RUN))["code"], "BUSY")
        self.assertEqual(self.receiver.receive(frame("HEARTBEAT", 4, epoch=epoch))["code"], "BAD_SEQUENCE")

    def test_endpoint_reset_retires_active_and_starts_with_a_new_epoch(self):
        epoch = self.grant()
        self.receiver.receive(self.start(epoch))
        self.receiver.reset("disconnect")
        self.assertEqual(self.events[-1]["reason"], "disconnect")
        self.assertEqual(self.receiver.receive(self.start(epoch))["code"], "STALE")
        self.assertNotEqual(self.grant(), epoch)

    def test_shape_framing_and_error_correlation(self):
        for line in [b'{"v":1,"v":1}', b"\xff", b"[]", b"{}\r", b'{"f":NaN}',
                     self.hello.replace(b'"seq":0', b'"seq":true'),
                     self.hello.replace(b'"seq":0', b'"seq":0e0')]:
            self.assertEqual(decode(line)[1], "BAD_FRAME")
        self.assertEqual(decode(frame("HELLO", 0, extra=True))[1], "BAD_FRAME")
        self.assertEqual(self.receiver.receive(self.hello.replace(b'"v":1', b'"v":2')),
                         {"v": 1, "type": "ERROR", "code": "BAD_VERSION", "run": RUN, "epoch": None, "seq": 0})
        self.assertEqual(self.receiver.receive(frame("START", 1, epoch="bad", condition="WE_FT")),
                         {"v": 1, "type": "ERROR", "code": "BAD_FRAME", "run": RUN, "epoch": None, "seq": 1})

    def test_split_coalesced_and_oversized_frames(self):
        reader = FrameReader()
        self.assertEqual(list(reader.read(b"ab")), [])
        self.assertEqual(list(reader.read(b"c\ndef\n")), [b"abc", b"def"])
        self.assertEqual(list(reader.read(b"x" * 513)), [])
        self.assertEqual(list(reader.read(b"\nnext\n")), [None, b"next"])
        self.assertEqual(list(reader.read(b"x" * 512 + b"\n")), [b"x" * 512])

    def test_tcp_peer_replies_to_legacy_frames_across_reads(self):
        with socket.create_server(("127.0.0.1", 0)) as listener:
            with socket.create_connection(listener.getsockname(), timeout=2) as client:
                server, _ = listener.accept()
                with server, client.makefile("rb") as replies:
                    worker = threading.Thread(target=handle_client,
                                              args=(server, self.receiver, self.events.append), daemon=True)
                    worker.start()
                    try:
                        client.sendall(self.hello[:12])
                        client.sendall(self.hello[12:] + b"\n")
                        epoch = json.loads(replies.readline())["epoch"]
                        client.sendall(self.start(epoch) + b"\n" + frame("STOP", 2, epoch=epoch) + b"\n")
                        self.assertEqual(json.loads(replies.readline())["state"], "ACTIVE")
                        self.assertEqual(json.loads(replies.readline())["state"], "IDLE")
                    finally:
                        client.shutdown(socket.SHUT_WR)
                        worker.join(timeout=2)
                    self.assertFalse(worker.is_alive())


if __name__ == "__main__":
    unittest.main()
