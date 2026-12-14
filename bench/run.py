"""Run a scenario against one or more local Avenvail images."""
import argparse
import json
import math
import platform
import statistics
import tempfile
import time
from bisect import bisect_left
from collections import defaultdict
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path

import PIL

from dataset import MARKER, dataset, manifest
from observe import check_limits, observe
from stack import docker, image_info, stack

CASES = ["smoke", "mixed", "unique", "identical", "photos", "stream", "library", "ocr", "idle"]


def latency(rows):
    values = sorted(row["ms"] for row in rows if row["status"] == 201)
    return {f"p{p}": values[math.ceil(p * len(values) / 100) - 1] if values else None
            for p in (50, 95, 99)}


def resources(series):
    """Use the app clock and the nearest worker sample for a simultaneous peak."""
    app, *workers = series
    memory = [r[1] for r in app]
    for worker in workers:
        for i, (tick, *_) in enumerate(app):
            j = bisect_left(worker, tick, key=lambda row: row[0])
            nearest = min(worker[max(0, j-1):j+1], key=lambda r: abs(r[0] - tick))
            memory[i] += nearest[1]
    cpu = sum((s[-1][2] - s[0][2]) / (s[-1][0] - s[0][0]) / 10000 for s in series if len(s) > 1)
    cpu_s = sum((s[-1][2] - s[0][2]) / 1e6 for s in series if len(s) > 1)
    return dict(peak_mb=round(max(memory) / 1e6, 2), cpu_pct=round(cpu, 3), cpu_s=round(cpu_s, 3),
                median_mb=round(statistics.median(memory) / 1e6, 2),
                final_mb=round(memory[-1] / 1e6, 2))


def window(rows, start, end=None):
    """Samples from the last one at or before start to the first one at or after end, so counters span the window."""
    i = bisect_left(rows, start, key=lambda r: r[0])
    first = i if i < len(rows) and rows[i][0] == start else max(0, i - 1)
    if end is None:
        return rows[first:]
    last = bisect_left(rows, end, key=lambda r: r[0])
    return rows[first:last + 1]


def settle(client, samples, end, expected, timeout, origin):
    ready = drain = quiet_since = None
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        now = time.monotonic()
        if ready is None and all(client.api(f"files?q={word}")["total"] == count
                                 for word, count in expected.items()):
            ready = round(time.monotonic() - end, 3)
        tail = samples[-3:]
        if len(tail) == 3 and origin + tail[0][0] >= end and all(not any(row[1:4]) for row in tail):
            if quiet_since is None:
                quiet_since = origin + tail[0][0]
            drain = round(quiet_since - end, 3)
            if ready is not None:
                break
        else:
            drain = quiet_since = None
        if drain is not None and now - end > drain + 5:
            break
        time.sleep(.5)
    return ready, drain


def measure(client, ids, paths, case, concurrency, args):
    expected = {}
    if paths:
        expected["sample0"] = 1
    if case in ("mixed", "unique", "ocr", "smoke"):
        expected["cobaltstone"] = 1 if case == "smoke" else 40
    if case == "ocr":
        expected[MARKER] = 200
    check_limits(ids, args.memory)
    with observe(ids) as (origin, samples):
        if not paths:
            time.sleep(120)
        start = time.monotonic()
        with ThreadPoolExecutor(concurrency) as pool:
            rows = list(pool.map(client.upload, enumerate(paths)))
        if not paths:
            time.sleep(900)
        end = time.monotonic()
        elapsed = end - start
        queue = samples["queue"]
        ready = drain = None
        if paths:
            ready, drain = settle(client, queue, end, expected, args.timeout, origin)
            time.sleep(args.recovery)
    series = [window(samples[name], start - origin, None if paths else end - origin) for name in sorted(ids)]
    if not all(series):
        raise RuntimeError("No resource samples in the measurement window")
    summary = dict(**latency(rows), seconds=round(elapsed, 3), files_s=round(
        sum(r["status"] == 201 for r in rows) / elapsed, 2),
        failed=sum(r["status"] != 201 for r in rows),
        missing_links=sum(r["status"] == 201 and not r["link"] for r in rows),
        search_s=ready, drain_s=drain, total_s=None if drain is None else round(elapsed + drain, 3),
        failed_jobs=queue[-1][5],
        **resources(series))
    if paths and summary["files_s"]:
        summary["cpu_ms_per_file"] = round(summary["cpu_s"] * 1000 / (len(paths) - summary["failed"]), 2)
    runtime = {}
    if args.diagnostics:
        for name, cid in ids.items():
            runtime[name] = [json.loads(line) for line in docker("exec", cid, "cat", "/tmp/bench.ndjson").splitlines()]
    return dict(summary=summary, uploads=rows, samples=samples, runtime=runtime,
                diagnostics=args.diagnostics, recovery_s=args.recovery,
                start_s=start-origin, end_s=end-origin, expected=expected)


def diagnostics(runtime):
    """Count, mean and max per meter instrument from the app's last diagnostics sample."""
    samples = runtime.get("app") or []
    if not samples:
        return {}
    timings = samples[-1]["timings"]
    return {name: dict(count=t["count"], mean=round(t["sum"] / t["count"], 2) if t["count"] else None,
                       max=round(t["max"], 2))
            for name, t in sorted(timings.items())}


def report(folder):
    groups = defaultdict(list)
    lines = ["# Avenvail synthetic benchmark", "",
             "| Run | Image | Case | Clients | Files/s | p50 ms | p95 ms | p99 ms | Failed | Missing links | Search s | Drain s | Total s | Peak MB | CPU % | CPU ms/file |",
             "|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
    detail = []
    for path in sorted(folder.glob("*.json")):
        result = json.loads(path.read_text())
        s = result["summary"]
        groups[(result["app"]["image"], result["case"], result["clients"])].append(s)
        cells = [path.stem, result["app"]["image"], result["case"], result["clients"]]
        cells += [s[k] for k in ("files_s", "p50", "p95", "p99", "failed", "missing_links",
                                  "search_s", "drain_s", "total_s", "peak_mb", "cpu_pct")]
        cells.append(s.get("cpu_ms_per_file"))
        lines.append("| " + " | ".join("—" if x is None else str(x) for x in cells) + " |")
        if result.get("runtime"):
            detail.extend(["", f"### {path.stem}", "", "| Instrument | Count | Mean | Max |", "|---|---:|---:|---:|"])
            detail.extend(f"| {name} | {d['count']} | {d['mean']} | {d['max']} |"
                          for name, d in diagnostics(result["runtime"]).items())
    lines.extend(["", "## Medians across runs", "",
                  "| Image | Case | Clients | Runs | Files/s | p50 ms | p95 ms | Search s | Drain s | Total s | Median MB | Peak MB | Final MB | CPU % | CPU ms/file |",
                  "|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|"])
    for group, rows in groups.items():
        cells = [*group, len(rows)]
        for key in ("files_s", "p50", "p95", "search_s", "drain_s", "total_s", "median_mb", "peak_mb", "final_mb", "cpu_pct", "cpu_ms_per_file"):
            values = [r.get(key) for r in rows]
            cells.append(round(statistics.median(values), 3) if None not in values else "—")
        lines.append("| " + " | ".join(map(str, cells)) + " |")
    if detail:
        lines.extend(["", "## Diagnostics", "", "Each table is the app's last sample: totals since it started. Durations overlap, so don't add them together.", *detail])
    (folder / "report.md").write_text("\n".join(lines) + "\n", encoding="utf8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", action="append", required=True)
    parser.add_argument("--case", choices=CASES, nargs="+", default=["smoke"])
    parser.add_argument("--clients", type=int, nargs="+", default=[4], choices=[1, 2, 4, 8, 16])
    parser.add_argument("--worker", default="ghcr.io/avenvail/avenvail-ocr:0.15.0")
    parser.add_argument("--memory", choices=["512m", "2g", "4g"], default="2g")
    parser.add_argument("--cpus", type=int, choices=[1, 2, 4], default=4)
    parser.add_argument("--repeat", type=int, default=1)
    parser.add_argument("--timeout", type=int, default=600)
    parser.add_argument("--recovery", type=int, default=1)
    parser.add_argument("--diagnostics", action="store_true")
    parser.add_argument("--out", type=Path, default=Path("bench/results"))
    args = parser.parse_args()
    if min(args.repeat, args.timeout, args.recovery) < 1:
        parser.error("repeat, timeout and recovery must be positive")
    folder = args.out / datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S%fZ")
    folder.mkdir(parents=True)
    print(folder, flush=True)
    host = docker("info", "--format", "{{.OperatingSystem}} {{.Architecture}} {{.NCPU}} {{.MemTotal}} {{.ServerVersion}}")
    environment = dict(docker=host, platform=platform.platform(), pillow=PIL.__version__,
                       python=platform.python_version(), storage="local anonymous volume",
                       memory=args.memory, cpus=args.cpus)
    images = [image_info(ref) for ref in args.image]
    failed = False
    index = 0
    for case in args.case:
        worker = image_info(args.worker) if case == "ocr" else None
        with tempfile.TemporaryDirectory() as tmp:
            paths = dataset(Path(tmp), case)
            data = manifest(paths)
            for clients in args.clients if case not in ("idle", "stream") else [1]:
                for rep in range(args.repeat):
                    for app in images[::(-1 if rep % 2 else 1)]:
                        index += 1
                        print(case, clients, app["image"], rep + 1, flush=True)
                        with stack(app["digest"], worker and worker["digest"], args.memory, args.diagnostics, args.cpus) as (client, ids):
                            result = measure(client, ids, paths, case, clients, args)
                        result.update(app=app, worker=worker, environment=environment, dataset=data,
                                      case=case, clients=clients, repeat=rep+1)
                        (folder / f"{index:03}.json").write_text(json.dumps(result, indent=2))
                        report(folder)
                        s = result["summary"]
                        print(s, flush=True)
                        failed |= bool(s["failed"] or s["missing_links"] or s["failed_jobs"]
                                       or (paths and (s["search_s"] is None or s["drain_s"] is None)))
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
