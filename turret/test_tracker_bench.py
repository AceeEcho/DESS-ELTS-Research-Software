import socket
import threading
import time
import unittest

from elts_listener import TrackerReceiver, handle_client
from tracker_bench.bench import Bench, TrackerExchange, settings_for


class BenchChecks(unittest.TestCase):
    def test_only_an_isolated_we_command_allows_start(self):
        bench = Bench()
        with self.assertRaisesRegex(ValueError, "isolated"):
            bench.send_command({"command": "START", "condition": "WE_FT"})
        with self.assertRaisesRegex(ValueError, "WE condition"):
            bench.send_command({"command": "START", "condition": "NE_FT", "outputsIsolated": True})

    def test_only_a_matching_ack_verifies_the_command(self):
        exchange = TrackerExchange(None, None, None)
        exchange.seq = 1
        exchange.epoch = "a" * 32
        valid = {"v": 1, "type": "ACK", "cmd": "START", "run": exchange.run, "seq": 1,
                 "epoch": exchange.epoch, "state": "ACTIVE"}
        self.assertEqual(exchange.match_reply("START", valid), "Verified ACK")
        for field, wrong in {"v": True, "run": "b" * 32, "seq": 2, "epoch": "b" * 32,
                             "cmd": "HELLO", "state": "IDLE"}.items():
            self.assertIsNone(exchange.match_reply("START", dict(valid, **{field: wrong})))

    def test_tcp_sends_only_the_requested_command_and_keeps_the_epoch(self):
        with socket.create_server(("127.0.0.1", 0)) as listener:
            listener.settimeout(3)
            bench = Bench()
            now = [0.0]

            def receive():
                client, _ = listener.accept()
                with client:
                    handle_client(client, TrackerReceiver(lambda _: None, now=lambda: now[0]), lambda _: None)

            worker = threading.Thread(target=receive, daemon=True)
            worker.start()
            bench.connect(settings_for({"transport": "tcp", "host": "127.0.0.1", "port": listener.getsockname()[1]}))
            try:
                self.assertEqual(bench.status()["events"], [])
                expected = []
                for command, state in (("HELLO", "granted"), ("START", "active"),
                                       ("HEARTBEAT", "active"), ("STOP", "idle")):
                    bench.send_command({"command": command, "condition": "WE_MT", "outputsIsolated": True})
                    result = bench.status()
                    self.assertEqual(result["phase"], "passed", result["message"])
                    self.assertEqual(result["session"], state)
                    expected.append(command)
                    sent = [event["frame"] for event in result["events"] if event["direction"] == "TX"]
                    self.assertEqual([frame["type"] for frame in sent], expected)
                    self.assertEqual(len({frame["run"] for frame in sent}), 1)
                    if command == "START":
                        time.sleep(.3)
                        self.assertEqual(bench.status()["events"], result["events"], "No automatic heartbeat")
                self.assertEqual([frame["seq"] for frame in sent], [0, 1, 2, 3])
                self.assertEqual(len({frame["epoch"] for frame in sent[1:]}), 1)

                bench.send_command({"command": "HELLO"})
                now[0] += 1
                bench.send_command({"command": "START", "condition": "WE_FT", "outputsIsolated": True})
                self.assertEqual(bench.status()["phase"], "failed")
                self.assertIn("STALE", bench.status()["message"])
                self.assertEqual(bench.status()["events"][-1]["frame"]["code"], "STALE")
            finally:
                bench.disconnect()
                worker.join(timeout=2)
            self.assertFalse(worker.is_alive())


if __name__ == "__main__":
    unittest.main()
