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

    def test_start_refreshes_an_expired_grant_and_stop_confirms_idle(self):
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
                bench.send_command({"command": "HELLO"})
                now[0] += 5
                bench.send_command({"command": "START", "condition": "WE_MT", "outputsIsolated": True})
                started = bench.status()
                self.assertEqual(started["session"], "active", started["message"])
                self.assertEqual(started["phase"], "passed", started["message"])
                time.sleep(.3)
                self.assertEqual(bench.status()["events"], started["events"], "No automatic heartbeat")

                bench.send_command({"command": "HEARTBEAT"})
                self.assertEqual(bench.status()["phase"], "passed")
                now[0] += 5
                bench.send_command({"command": "HEARTBEAT"})
                self.assertEqual(bench.status()["phase"], "failed")
                self.assertEqual(bench.status()["events"][-1]["frame"]["code"], "STALE")
                bench.send_command({"command": "STOP"})
                result = bench.status()
                self.assertEqual(result["phase"], "passed", result["message"])
                self.assertEqual(result["session"], "idle")
                self.assertEqual(result["events"][-1]["frame"]["state"], "IDLE")

                sent = [event["frame"] for event in result["events"] if event["direction"] == "TX"]
                self.assertEqual([frame["type"] for frame in sent],
                                 ["HELLO", "HELLO", "START", "HEARTBEAT", "HEARTBEAT", "STOP", "HELLO", "STOP"])
                self.assertEqual([frame["seq"] for frame in sent], [0, 0, 1, 2, 3, 4, 0, 1])
                self.assertEqual(len({frame["epoch"] for frame in sent[2:6]}), 1)
            finally:
                bench.disconnect()
                worker.join(timeout=2)
            self.assertFalse(worker.is_alive())

    def test_test_run_stays_active_and_stops_at_button_or_deadline(self):
        for automatic in (False, True):
            with self.subTest(automatic=automatic), socket.create_server(("127.0.0.1", 0)) as listener:
                listener.settimeout(3)
                bench = Bench(duration_seconds=1.5 if automatic else 3)
                receiver_states = []
                receiver = TrackerReceiver(receiver_states.append)

                def receive():
                    client, _ = listener.accept()
                    with client:
                        handle_client(client, receiver, lambda _: None)

                worker = threading.Thread(target=receive, daemon=True)
                worker.start()
                bench.connect(settings_for({"transport": "tcp", "host": "127.0.0.1",
                                            "port": listener.getsockname()[1]}))
                try:
                    bench.start_test({"condition": "WE_FT", "outputsIsolated": True})
                    self.assertTrue(bench.status()["running"])
                    time.sleep(1.1)
                    self.assertTrue(bench.status()["running"], bench.status()["message"])
                    if not automatic:
                        bench.stop_test()
                    deadline = time.monotonic() + 2
                    while bench.status()["running"] and time.monotonic() < deadline:
                        time.sleep(.01)
                    result = bench.status()
                    self.assertEqual(result["phase"], "passed", result["message"])
                    self.assertEqual(result["session"], "idle")
                    acked = [event["frame"]["cmd"] for event in result["events"] if event["label"] == "Verified ACK"]
                    self.assertEqual(acked[:2], ["HELLO", "START"])
                    self.assertGreaterEqual(acked.count("HEARTBEAT"), 4)
                    self.assertEqual(acked[-1], "STOP")
                    self.assertEqual([event["state"] for event in receiver_states], ["ACTIVE", "IDLE"])
                    self.assertEqual(receiver_states[-1]["reason"], "stop")
                    time.sleep(.3)
                    self.assertEqual(bench.status()["events"], result["events"])
                finally:
                    bench.disconnect()
                    worker.join(timeout=2)
                self.assertFalse(worker.is_alive())


if __name__ == "__main__":
    unittest.main()
