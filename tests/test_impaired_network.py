import contextlib
import importlib.util
import io
from pathlib import Path
import random
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location(
    "impaired_network", Path(__file__).resolve().parents[1] / "scripts" / "Test-ImpairedNetwork.py")
relay = importlib.util.module_from_spec(spec)
spec.loader.exec_module(relay)


class ImpairedNetworkTests(unittest.TestCase):
    def parse(self, *flags):
        args, links = relay.parse_args(["--game-path", "offline fixture", *flags])
        return args, links["client_to_host"], links["host_to_client"]

    def test_legacy_defaults_and_overrides(self):
        args, up, down = self.parse()
        self.assertEqual(args.seed, 20261110)
        self.assertEqual((up.delay_ms, up.jitter_ms, up.loss_percent, up.bandwidth_mbps,
                          up.burst_every, up.burst_ms), (50, 20, 1, 10, 17, 120))
        self.assertEqual(up, down)
        _, up, down = self.parse("--jitter-ms", "14", "--bandwidth-mbps", "5", "--burst-every", "9", "--burst-ms", "130")
        self.assertEqual((up.jitter_ms, up.bandwidth_mbps, up.burst_every, up.burst_ms), (14, 5, 9, 130))
        self.assertEqual(up, down)

    def test_named_presets(self):
        for name, delays in (("balanced-100ms", (50, 50)), ("asym-20-100", (20, 100)), ("asym-100-20", (100, 20))):
            with self.subTest(name=name):
                _, up, down = self.parse("--profile", name)
                self.assertEqual((up.delay_ms, down.delay_ms), delays)
                self.assertEqual(up.loss_percent + down.loss_percent + up.jitter_ms + down.jitter_ms, 0)
        _, up, down = self.parse("--profile", "jitter-30ms")
        self.assertEqual((up.jitter_ms, down.jitter_ms), (30, 30))
        _, up, down = self.parse("--profile", "bw-1mbps")
        self.assertEqual((up.bandwidth_mbps, down.bandwidth_mbps), (1, 1))
        self.assertEqual((up.delay_ms, down.delay_ms), (0, 0))
        for ms in (300, 1000, 2500):
            _, up, down = self.parse("--profile", f"stall-{ms}ms")
            self.assertEqual((up.burst_ms, down.burst_ms, up.burst_every, down.burst_every), (ms, ms, 17, 17))

    def test_directional_options_override_shared_options_and_preset(self):
        args, up, down = self.parse(
            "--profile", "asym-20-100", "--delay-ms", "40", "--uplink-delay-ms", "25",
            "--downlink-jitter-ms", "12", "--uplink-loss-percent", "3", "--downlink-reorder-percent", "10",
            "--downlink-reorder-ms", "30", "--uplink-burst-every", "4", "--uplink-burst-ms", "300",
            "--downlink-bandwidth-mbps", "2", "--seed", "42")
        self.assertEqual(args.seed, 42)
        self.assertEqual((up.delay_ms, up.loss_percent, up.burst_every, up.burst_ms), (25, 3, 4, 300))
        self.assertEqual((down.delay_ms, down.jitter_ms, down.reorder_percent, down.reorder_ms, down.bandwidth_mbps),
                         (40, 12, 10, 30, 2))

    def test_invalid_values_rejected(self):
        for flags in (("--uplink-loss-percent", "101"), ("--downlink-jitter-ms", "nan"), ("--delay-ms", "-1"),
                      ("--burst-every", "1", "--burst-ms", "1500"), ("--camp-stop", "TwoBattles"),
                      ("--timeout-cut",), ("--relay-reconnect",)):
            with self.subTest(flags=flags), contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as failure:
                self.parse(*flags)
            self.assertEqual(failure.exception.code, 2)

    def test_stall_queue_and_reorder_accounting(self):
        _, up, _ = self.parse("--profile", "stall-300ms")
        link = relay.Impairment(up, random.Random(1))
        self.assertAlmostEqual(link.schedule(17, 17, 100), 17.05)
        self.assertIsNone(link.schedule(17.1, 17.1, 100))
        self.assertAlmostEqual(link.schedule(17.31, 17.31, 100), 17.36)
        self.assertEqual((link.received, link.dropped, link.burst_dropped), (3, 1, 1))
        _, up, _ = self.parse("--profile", "bw-1mbps", "--uplink-reorder-percent", "100", "--uplink-reorder-ms", "10")
        link = relay.Impairment(up, random.Random(1))
        self.assertAlmostEqual(link.schedule(10, 10, 972), 10.018)
        self.assertAlmostEqual(link.schedule(10, 10, 972), 10.026)
        link.record_forward(2, 26, 27, 972)
        link.record_forward(1, 18, 30, 972)
        report = link.report()
        self.assertEqual((report["reorder_injected"], report["reordered"], report["bytes"]), (2, 1, 1944))
        self.assertAlmostEqual(report["max_queue_ms"], 26)
        self.assertEqual(report["mean_injected_delay_ms"], 22)

    @patch.dict(relay.os.environ, THOIFNET_PHASE6_OBS="1", THOIFNET_PHASE6_SCENARIO="6g-cut", THOIFNET_PARITY="")
    def test_timeout_cut_isolates_the_first_session(self):
        flags = ("--mode", "HeroCamp", "--relay-reconnect")
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            self.parse(*flags)  # 6g-cut must explicitly request a cut.
        args, up, down = self.parse(*flags, "--timeout-cut", "--loss-percent", "0")
        links = {"client_to_host": up, "host_to_client": down}
        first = relay.RelaySession(1, 2, links, args.profile, 1)
        reconnect = relay.RelaySession(3, 4, links, args.profile, 3)
        for name, channel in first.directions.items():
            self.assertIsNotNone(channel.schedule(1, 1, 100))
            channel.cut = True
            self.assertTrue(channel.drop_if_cut())  # Already queued when the cut started.
            self.assertIsNone(channel.schedule(2, 2, 100))
            self.assertEqual((channel.received, channel.cut_dropped, channel.report()["random_dropped"]), (2, 2, 0))
            self.assertIsNotNone(reconnect.directions[name].schedule(3, 3, 100))

        armed, timeout = '{"name":"timeoutCut"}', "Peer disconnected: Timeout"
        host = {"Role": "host", "Markers": [armed, timeout]}
        guest = {"Role": "client", "Markers": [armed, timeout]}
        self.assertEqual(relay.timeout_cut_roles([host, guest]), ["host", "client"])
        for invalid in ([timeout, armed], [timeout], [armed, '{"name":"guestLeave"}', timeout]):
            with self.subTest(markers=invalid):
                guest["Markers"] = invalid
                self.assertEqual(relay.timeout_cut_roles([host, guest]), ["host"])

    def test_seed_replays_loss_and_jitter(self):
        def run(seed):
            link = relay.Impairment(relay.Link(loss_percent=20, reorder_percent=20), random.Random(seed))
            return [link.schedule(i * .01, i * .01, 100) for i in range(100)]
        self.assertEqual(run(23), run(23))
        self.assertNotEqual(run(23), run(24))


if __name__ == "__main__":
    unittest.main()
