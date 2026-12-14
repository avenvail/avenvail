import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from dataset import dataset, manifest
from run import latency, report, resources, settle
from stack import Client


class BenchmarkTests(unittest.TestCase):
    def test_nearest_rank_ignores_failed_uploads(self):
        rows = [dict(status=201, ms=i) for i in range(1, 101)]
        rows.append(dict(status=500, ms=1000))
        self.assertEqual(latency(rows), dict(p50=50, p95=95, p99=99))
        self.assertIsNone(latency(rows[-1:])["p95"])

    def test_peak_combines_concurrent_samples(self):
        app = [[1, 80_000_000, 0], [2, 30_000_000, 1_000_000]]
        worker = [[1.1, 10_000_000, 0], [2.1, 30_000_000, 500_000]]
        result = resources([app, worker])
        self.assertEqual(result, dict(peak_mb=90, final_mb=60, median_mb=75, cpu_pct=150))

    def test_repeatable_data(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            a = manifest(dataset(folder, "smoke"))
            self.assertEqual(a, manifest(dataset(folder, "smoke")))
            shared = manifest(dataset(folder, "identical"))
            self.assertEqual(shared["count"], 420)
            self.assertEqual(len(shared["sha256"]), 1)

    def test_drain_requires_three_quiet_samples_after_burst(self):
        queue = [[t, 0, 0, 0] for t in (1, 2, 3)]
        client = Mock()
        client.api.return_value = {"total": 1}
        with patch("run.time.monotonic", return_value=104), patch("run.time.sleep") as sleep:
            sleep.side_effect = lambda _: queue.append([4, 0, 0, 0])
            self.assertEqual(settle(client, queue, 102, {"word": 1}, 5, 100), (2, 0))
            sleep.assert_called_once()

    def test_upload_results_exclude_credentials_and_response_urls(self):
        client = Client(8080)
        client.token = "private-token"
        conn = client.local.conn = Mock()
        response = conn.getresponse.return_value
        response.status = 201
        response.read.return_value = b'{"shareUrl":"private-url","url":"private-url/raw","size":3}'
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "test.bin"
            path.write_bytes(b"abc")
            row = client.upload((0, path))
            self.assertTrue(row["link"])
            self.assertNotIn("private", json.dumps(row))
            response.read.return_value = b'{"size":3}'
            self.assertFalse(client.upload((0, path))["link"])
            response.read.return_value = b'{"size":2}'
            self.assertEqual(client.upload((0, path))["status"], 0)

    def test_report_keeps_repeats_and_groups_medians(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            for i, rate in enumerate([3, 100, 5]):
                summary = dict(files_s=rate, p50=1, p95=2, p99=3, failed=0, missing_links=0,
                               search_s=1, drain_s=2, peak_mb=20, cpu_pct=50, median_mb=10)
                data = dict(summary=summary, app=dict(image="app"), clients=4, case="mixed")
                (folder / f"{i}.json").write_text(json.dumps(data))
            report(folder)
            self.assertIn("| app | mixed | 4 | 3 | 5 |", (folder / "report.md").read_text(encoding="utf8"))
