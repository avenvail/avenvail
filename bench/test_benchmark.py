import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from dataset import clips, dataset, manifest
from observe import check_limits, limit_bytes
from run import diagnostics, encoding, isolation_failures, latency, report, resources, settle, window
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
        self.assertEqual(result, dict(peak_mb=90, final_mb=60, median_mb=75, cpu_pct=150, cpu_s=1.5,
                                      worker_peak_mb=30))

    def test_written_bytes_add_up_across_containers(self):
        app = [[1, 10, 0, 0, 1_000_000], [2, 10, 0, 0, 5_000_000]]
        worker = [[1, 10, 0, 0, 0], [2, 10, 0, 0, 2_000_000]]
        self.assertEqual(resources([app, worker])["written_mb"], 6)
        self.assertNotIn("written_mb", resources([[r[:4] for r in app]]))

    def test_video_isolation_gate(self):
        good = dict(idle_video_ms=100, busy_video_ms=140, video_ratio=1.4, idle_photo_ms=50, busy_photo_ms=55,
                    photo_ratio=1.1, encoding=True, scratch_mb=50, reclaim_s=0.2)
        self.assertEqual(isolation_failures(good), [])
        self.assertTrue(isolation_failures(dict(good, busy_video_ms=300, video_ratio=3.0)))
        self.assertTrue(isolation_failures(dict(good, busy_photo_ms=80)))
        self.assertTrue(isolation_failures(dict(good, idle_photo_ms=None, photo_ratio=None)))
        self.assertTrue(isolation_failures(dict(good, reclaim_s=100)))
        self.assertTrue(isolation_failures(dict(good, reclaim_s=None)))
        self.assertTrue(isolation_failures(dict(good, encoding=False)))
        self.assertTrue(isolation_failures(dict(good, scratch_mb=0)))

    def test_only_the_workers_own_encoding_status_counts(self):
        self.assertTrue(encoding(dict(state="encoding", progress=.1)))
        self.assertFalse(encoding(dict(state="queued", progress=None)))
        self.assertFalse(encoding(dict(state="completed", progress=1)))
        self.assertFalse(encoding(None))

    def test_the_gate_compares_the_unrounded_ratio(self):
        good = dict(idle_video_ms=800, busy_video_ms=1200, video_ratio=1.5, idle_photo_ms=50, busy_photo_ms=55,
                    photo_ratio=1.1, encoding=True, scratch_mb=50, reclaim_s=0.2)
        self.assertEqual(isolation_failures(good), [])
        self.assertTrue(isolation_failures(dict(good, busy_video_ms=1203, video_ratio=1.5)))

    def test_clip_generation_runs_without_a_user_where_the_host_has_none(self):
        with tempfile.TemporaryDirectory() as tmp, patch("dataset.subprocess.run") as run, patch("dataset.os") as fake_os:
            del fake_os.getuid
            run.return_value.returncode = 0
            clips(Path(tmp), "media", [3])
            self.assertNotIn("-u", run.call_args.args[0])

    def test_video_isolation_uploads_distinct_files_before_and_during_the_encode(self):
        with tempfile.TemporaryDirectory() as tmp, patch("dataset.clips") as clips:
            folder = Path(tmp)
            clips.return_value = [folder / f"clip{i}.mov" for i in range(13)]
            paths = dataset(folder, "video-isolation", "media")
            clips.assert_called_once_with(folder, "media", [60] + [3] * 12)
            self.assertEqual(paths[0].name, "clip0.mov")
            idle, busy = paths[1:13], paths[13:]
            self.assertEqual([p.suffix for p in idle], [".mov"] * 6 + [".jpg"] * 6)
            self.assertEqual([p.suffix for p in busy], [".mov"] * 6 + [".jpg"] * 6)
            self.assertEqual(len(set(paths)), 25)
            self.assertEqual(len(manifest([p for p in paths if p.suffix == ".jpg"])["sha256"]), 12)

    def test_window_keeps_the_samples_around_its_edges(self):
        rows = [[t, 0, t * 1e6] for t in (0.5, 1.5, 2.5, 3.5)]
        self.assertEqual([0.5, 1.5, 2.5, 3.5], [r[0] for r in window(rows, 1.0)])
        self.assertEqual([1.5, 2.5], [r[0] for r in window(rows, 1.5, 2.5)])
        self.assertEqual([0.5, 1.5, 2.5], [r[0] for r in window(rows, 1.0, 2.0)])
        self.assertEqual(2.0, resources([window(rows, 1.0, 2.0)])["cpu_s"])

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
                               search_s=1, drain_s=2, total_s=7, peak_mb=20, cpu_pct=50, median_mb=10)
                data = dict(summary=summary, app=dict(image="app"), clients=4, case="mixed")
                (folder / f"{i}.json").write_text(json.dumps(data))
            report(folder)
            self.assertIn("| app | mixed | 4 | 3 | 5 |", (folder / "report.md").read_text(encoding="utf8"))

    def test_report_lists_total_time_and_diagnostics(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            summary = dict(files_s=10, p50=1, p95=2, p99=3, failed=0, missing_links=0, search_s=1,
                           drain_s=2, total_s=7.5, peak_mb=20, cpu_pct=50, median_mb=10, final_mb=9)
            timings = {"avenvail.upload.service{begin_wait=lt150}": dict(count=4, sum=100.0, max=40.0)}
            runtime = dict(app=[dict(timings={}), dict(timings=timings)])
            data = dict(summary=summary, app=dict(image="app"), clients=4, case="mixed", runtime=runtime)
            (folder / "1.json").write_text(json.dumps(data))
            report(folder)
            text = (folder / "report.md").read_text(encoding="utf8")
            self.assertIn("| 2 | 7.5 | 20 |", text)
            self.assertIn("| avenvail.upload.service{begin_wait=lt150} | 4 | 25.0 | 40.0 |", text)

    def test_diagnostics_handles_runs_without_samples(self):
        self.assertEqual(diagnostics({}), {})
        zero = dict(app=[dict(timings={"a": dict(count=0, sum=0, max=0)})])
        self.assertEqual(diagnostics(zero), {"a": dict(count=0, mean=None, max=0)})

    def test_memory_limits_must_be_the_containers_own(self):
        self.assertEqual(limit_bytes("512m"), 536870912)
        self.assertEqual(limit_bytes("2g"), 2147483648)
        with patch("observe.docker", return_value="2147483648\n"):
            check_limits({"app": "a"}, "2g")
        with patch("observe.docker", return_value="9223372036854771712\n"), self.assertRaises(RuntimeError):
            check_limits({"app": "a"}, "2g")
