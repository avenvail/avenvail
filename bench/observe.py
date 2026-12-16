"""Read-only observers for Linux Docker (cgroup v2, or v1 as on some cloud hosts)."""
import contextlib
import json
import subprocess
import threading
import time

from stack import docker

PYTHON = "python:3.13-slim@sha256:168d3a5d10f2152f8e8d77b6843ac82c22a846cfefeef7afdf9aa630404e82a7"

# Keep the SQLite observer outside the measured app cgroup.
QUEUE = """
import sqlite3, time, json
db = sqlite3.connect('file:/data/db/avenvail.db?mode=ro', uri=True)
while True:
    print(json.dumps(db.execute('''
        SELECT (SELECT COUNT(*) FROM Jobs WHERE State='Queued' AND
                 (COALESCE(DedupKey,'') NOT LIKE 'recurring:%' OR DueAt <= datetime('now','+1 second'))),
               (SELECT COUNT(*) FROM Jobs WHERE State='Running'),
               (SELECT COUNT(*) FROM OutboxEvents WHERE DispatchedAt IS NULL),
               (SELECT COUNT(*) FROM Jobs WHERE State='Succeeded'),
               (SELECT COUNT(*) FROM Jobs WHERE State='Failed')
    ''').fetchone()), flush=True)
    time.sleep(.5)
"""

STATS = r"""
cd /sys/fs/cgroup || exit 1
while true; do
  if [ -f memory.current ]; then
    read mem < memory.current
    read key cpu rest < cpu.stat
    stat=memory.stat
    written=$(awk '{for (i = 2; i <= NF; i++) if ($i ~ /^wbytes=/) s += substr($i, 8)} END {print s + 0}' io.stat 2>/dev/null || echo 0)
  else
    read mem < memory/memory.usage_in_bytes
    read ns < cpuacct/cpuacct.usage
    cpu=$((ns / 1000))
    stat=memory/memory.stat
    written=$(awk '$2 == "Write" {s += $3} END {print s + 0}' blkio/blkio.throttle.io_service_bytes 2>/dev/null || echo 0)
  fi
  awk -v m="$mem" -v c="$cpu" -v w="$written" '
    $1=="inactive_file" || $1=="total_inactive_file" {cache=$2}
    $1=="VmRSS:" {printf "[%.0f,%.0f,%.0f,%.0f]\n", m-cache,c,$2*1024,w; fflush()}
  ' $stat /proc/1/status
  sleep 1
done
"""


LIMIT = r"""
cd /sys/fs/cgroup || exit 1
if [ -f memory.max ]; then cat memory.max; else cat memory/memory.limit_in_bytes; fi
"""

UNITS = {"m": 1024 ** 2, "g": 1024 ** 3}


def limit_bytes(memory):
    """Bytes for a Docker memory flag such as 512m or 2g."""
    return int(memory[:-1]) * UNITS[memory[-1].lower()]


def check_limits(ids, memory):
    """Fail unless each container sees its own cgroup, so samples aren't the host's or the parent's."""
    expected = limit_bytes(memory)
    for name, cid in ids.items():
        seen = docker("exec", cid, "sh", "-ec", LIMIT).strip()
        if seen != str(expected):
            raise RuntimeError(f"{name} reads a memory limit of {seen}, not {expected}: its cgroup isn't the container's")


@contextlib.contextmanager
def observe(ids):
    series = {}
    start = time.monotonic()

    def read(name, stream):
        for line in stream:
            series[name].append([round(time.monotonic() - start, 3), *json.loads(line)])

    with contextlib.ExitStack() as cleanup:
        observer = docker("run", "-d", "--network=none", "--volumes-from", ids["app"] + ":ro",
                          PYTHON, "python", "-c", QUEUE)
        cleanup.callback(docker, "rm", "-f", observer)
        commands = {"queue": ["logs", "-f", observer]}
        for name, cid in ids.items():
            commands[name] = ["exec", cid, "sh", "-ec", STATS]
        threads = []
        for name, command in commands.items():
            series[name] = []
            p = subprocess.Popen(["docker", *command], stdout=subprocess.PIPE, text=True)
            cleanup.callback(p.wait)
            cleanup.callback(p.terminate)
            t = threading.Thread(target=read, args=(name, p.stdout), daemon=True)
            t.start()
            threads.append(t)
        for _ in range(100):
            if all(series.values()):
                break
            time.sleep(.1)
        else:
            raise RuntimeError("No observer samples. Check the cgroup files and database schema.")
        yield start, series
        if not all(t.is_alive() for t in threads):
            raise RuntimeError("Observer stopped unexpectedly")
