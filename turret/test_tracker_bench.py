import socket
import threading
import time
import unittest

from elts_listener import TrackerReceiver, handle_client
from tracker_bench.bench import Bench, TrackerExchange, settings_for


class BenchChecks(unittest.TestCase):
    def test_only_an_isolated_we_cycle_allows_start(self):
        settings = {"mode": "cycle", "transport": "tcp", "host": "127.0.0.1", "port": 5050,
                    "condition": "WE_FT"}
        with self.assertRaisesRegex(ValueError, "isolated"):
            settings_for(settings)
        with self.assertRaisesRegex(ValueError, "WE condition"):
            settings_for(dict(settings, condition="NE_FT", outputsIsolated=True))
        self.assertEqual(settings_for(dict(settings, mode="probe"))["mode"], "probe")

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

    def test_tcp_probe_lifecycle_and_early_stop(self):
        for mode, cancel in (("probe", False), ("cycle", False), ("cycle", True)):
            with self.subTest(mode=mode, cancel=cancel), socket.create_server(("127.0.0.1", 0)) as listener:
                bench = Bench()
                port = listener.getsockname()[1]
                listener.settimeout(3)
                receiver_errors = []

                def receive():
                    try:
                        client, _ = listener.accept()
                        with client:
                            handle_client(client, TrackerReceiver(lambda _: None), lambda _: None)
                    except OSError as error:
                        receiver_errors.append(error)

                worker = threading.Thread(target=receive, daemon=True)
                worker.start()
                bench.start(settings_for({"mode": mode, "transport": "tcp", "host": "127.0.0.1", "port": port,
                                          "condition": "WE_MT", "outputsIsolated": True}))
                if cancel:
                    deadline = time.monotonic() + 2
                    while time.monotonic() < deadline:
                        if any(event["label"] == "Verified ACK" and event["frame"]["cmd"] == "START"
                               for event in bench.status()["events"]):
                            bench.stop()
                            break
                        time.sleep(.01)
                bench.worker.join(timeout=4)
                worker.join(timeout=4)
                self.assertFalse(bench.worker.is_alive())
                self.assertFalse(worker.is_alive())
                self.assertEqual(receiver_errors, [])
                result = bench.status()
                self.assertEqual(result["phase"], "stopped" if cancel else "passed", result["message"])
                commands = [event["frame"]["cmd"] for event in result["events"] if event["label"] == "Verified ACK"]
                if mode == "probe":
                    self.assertEqual(commands, ["HELLO"])
                elif cancel:
                    self.assertEqual(commands, ["HELLO", "START", "STOP"])
                else:
                    self.assertEqual(commands, ["HELLO", "START", "HEARTBEAT", "HEARTBEAT", "HEARTBEAT", "STOP"])


if __name__ == "__main__":
    unittest.main()
