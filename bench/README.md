# Upload benchmarks

Run from the repository root on a quiet host with Linux Docker (cgroup v2, or v1 as on some cloud hosts; at least four CPUs), Python 3.11+ and Pillow 13.0.0. Use the .NET 10 SDK for optional diagnostics. Use trusted local Avenvail images. No running instance, host data path, access token or Compose project is required.

```sh
python -m pip install Pillow==13.0.0
python -m unittest discover -s bench
docker pull ghcr.io/avenvail/avenvail:0.15.0
docker build --build-arg REVISION="$(git rev-parse HEAD)" -t av-bench:candidate .
python bench/run.py --image av-bench:candidate
python bench/run.py --image ghcr.io/avenvail/avenvail:0.15.0 --image av-bench:candidate --case mixed unique --repeat 3 --recovery 5
```

Each run starts a new app on a random loopback port with a private Docker network, a private cgroup namespace and anonymous volumes. Before sampling, the harness checks that each container reads its own memory limit, so samples can't come from the host's cgroup. The harness sets up a temporary account, creates an upload token, and removes only containers, volumes and networks it created. The read-only queue observer uses a pinned Python image, pulled on first use. The app and optional OCR worker each get four CPUs and a 2 GiB limit by default. Use `--cpus 2 --memory 512m` for the constrained case. The app upload limit is raised to 1 GiB.

## Workloads

The data is synthetic. Comparing results with a different dataset or host can be misleading. The mixed set has 20 screenshot-like PNGs, four text PDFs, three image PDFs and 15 noise JPEGs, three at 4000 × 3000. A cold burst starts after account setup. The first upload includes any remaining initialization.

| Case | Work |
| --- | --- |
| smoke | Four files, one per format |
| mixed | 42 fixtures repeated ten times |
| unique | 420 individually generated files in the same proportions |
| identical | 420 copies of one PNG |
| photos | 30 large JPEG uploads |
| stream | One 1 GiB zero-filled stream |
| library | 10,000 small binary uploads with distinct names and identical contents |
| ocr | Mixed set with the searchable-images workflow and local worker |
| idle | Two minutes of rest followed by 15 minutes of sampling |
| video | Six 10-second portrait HDR HEVC phone-style clips through an intake workflow with Resize video (720 high), Change frame rate (24) and Compress video, applied in one encode and saved as the upload |
| video-isolation | Six clips and six large photos with the media worker idle, then six more of each during a long *Higher quality* encode, then the encode is cancelled |
| idle-media | The idle case with the media worker and a Compress video workflow |

```sh
python bench/run.py --image av-bench:candidate --case mixed --clients 1 2 4 8 16
python bench/run.py --image av-bench:candidate --case idle
docker pull ghcr.io/avenvail/avenvail-ocr:0.15.0
python bench/run.py --image av-bench:candidate --case ocr --worker ghcr.io/avenvail/avenvail-ocr:0.15.0
docker build -f workers/media/Dockerfile -t av-media:candidate .
python bench/run.py --image av-bench:candidate --media-worker av-media:candidate --case video video-isolation --cpus 2
python bench/run.py --image av-bench:candidate --media-worker av-media:candidate --case idle-media
dotnet build bench/hook -c Release
python bench/run.py --image av-bench:candidate --case mixed --diagnostics
```

## Reading a run

Each timestamped directory under `bench/results` contains raw JSON per run and a Markdown comparison. Image order reverses on alternating repeats. Compare medians and inspect individual runs for variance. Use the same case, clients, resource limits and recovery window. Record the image digest as well as the source revision, especially for local builds. The manual GitHub workflow compares against 0.15.0 unless its `baseline` input names another image, and uploads the same files as an artifact. It does not deploy or push images.

- Latency covers sending each multipart request and reading the response. Percentiles use nearest rank on successful uploads. Throughput counts accepted files per burst second. Status 0 includes transport errors and size mismatches. Returned link pairs are checked without persisting their values.
- Total is the main figure: seconds from the first upload until the queue has drained (burst plus drain). CPU ms/file is the CPU time of every container in the run, divided by accepted uploads; it includes drain and the recovery window, so compare it at equal `--recovery`. Search and drain times start at the last response. The search probes check a filename, all text PDF markers where applicable, and all 200 PNG markers with OCR. Drain is the first of three consecutive quiet samples after the burst. A nonzero exit signals upload, link, job, search or drain failure. Extend `--timeout` for slow backlogs.
- Queue rows contain elapsed seconds, queued, running, undispatched, succeeded and failed counts. Only future recurring work is excluded. The observer polls SQLite every half second.
- App and worker rows contain elapsed seconds, cgroup memory minus inactive file cache in bytes, cumulative CPU microseconds, process RSS bytes and cumulative bytes written. Samples are about a second apart and can miss brief peaks. CPU counters run from the last sample before the first upload, so the start of the burst is counted. CPU is a percentage of one core across the measurement window, including processing and recovery. MB is decimal. Final memory is the last sample after waiting `--recovery` seconds following the probes. Sampling itself consumes some CPU.
- The video cases need `--media-worker`, an image with encode jobs, and run only against app images that have the Compress video step (the video case also needs Resize video and Change frame rate). Their clips are made before measuring with the media worker image's own ffmpeg: H.265 10-bit HLG at 1920 × 1080 with a 90° rotation and AAC sound, like a recent phone's. The video case also reports how many uploads were saved as MP4 and the input and output sizes. A run fails unless every clip is compressed.
- Video isolation reports, for videos and photos, the median milliseconds from the start of each upload until its thumbnail (and for videos, media details) is ready, with the worker idle and during the encode, and their ratio. It starts the busy uploads only once the worker's own job status, looked up by the step's idempotency key, shows it encoding with some progress, and checks after each upload that it still is and has moved on. A ratio is compared with the gate before it's rounded for the report. It then cancels the encode and reports how many seconds until the worker's `/scratch` is back to its size before the encode. A run fails unless every file got its thumbnail, the encode ran and held scratch space throughout, each ratio is at most 1.5, and the scratch space was back within 10 seconds. The report's Gate column names what failed. On Windows, the clips are written as Docker Desktop's default user.
- Written MB is from each container's cgroup block I/O counters, so it covers files written to disk, not to memory. Hosts whose storage isn't a block device that the cgroup can see, such as some cloud VMs, report 0. Worker peak MB is the largest single sample of the workers alone.
- The optional startup hook records managed bytes, cumulative allocation and GC counts, thread-pool threads and queued work items, EF command counts, and the count, total and maximum of every `Avenvail.Performance` instrument, split by tag (for example `operation=upload` or `begin_wait=lt150`). The report lists them per run under Diagnostics. The instruments are described in the developer docs under Performance testing. On instrumented builds the upload transaction begin timer includes acquisition overhead. Transaction duration covers work through commit. Storage includes flush, and job timing includes completion handling. Overlapping durations cannot be added together. No SQL text, credentials or uploaded content are collected.

For overhead, compare an unchanged build and the instrumented candidate with diagnostics off, then repeat with diagnostics on separately. Keep diagnostic runs out of the milestone comparison. Do not run tests or builds alongside a timed comparison.
