"""Deterministic synthetic fixtures. All generation happens before measurement."""
import hashlib
import io
import os
import random
import subprocess
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

MARKER = "watermelon"
GIB = 1 << 30


def pdf(index):
    content = f"BT /F1 26 Tf 50 650 Td (cobaltstone document {index}) Tj ET"
    objects = [
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] "
        "/Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        f"<< /Length {len(content)} >>\nstream\n{content}\nendstream",
    ]
    body = "%PDF-1.4\n"
    offsets = ""
    for n, obj in enumerate(objects, 1):
        offsets += f"{len(body):010} 00000 n \n"
        body += f"{n} 0 obj\n{obj}\nendobj\n"
    return (body + f"xref\n0 6\n0000000000 65535 f \n{offsets}"
            f"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{len(body)}\n%%EOF\n").encode()


def fixture(index):
    slot = index % 42
    if 20 <= slot < 24:
        return "pdf", pdf(index)
    out = io.BytesIO()
    if slot < 27:
        im = Image.new("RGB", (1920, 1080), "white")
        draw = ImageDraw.Draw(im)
        draw.text((160, 240), f"{MARKER} report {index}", fill="black",
                  font=ImageFont.load_default(size=84))
        if slot < 20:
            im.save(out, "PNG")
            return "png", out.getvalue()
        im.save(out, "PDF", creationDate=False, modDate=False)
        return "pdf", out.getvalue()
    size = (4000, 3000) if slot >= 39 else (800, 600)
    pixels = random.Random(index).randbytes(size[0] * size[1])
    Image.frombytes("L", size, pixels).convert("RGB").save(out, "JPEG", quality=40)
    return "jpg", out.getvalue()


CLIP = ("ffmpeg -nostdin -v error -f lavfi -i 'testsrc2=size=1920x1080:rate=30,noise=alls=6:allf=t:all_seed={seed},"
        "format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=arib-std-b67:colorspace=bt2020nc:range=tv' "
        "-f lavfi -i sine=frequency={tone}:sample_rate=48000 -t {seconds} -map 0 -map 1 -c:v libx265 -preset ultrafast "
        "-x265-params log-level=error:crf=24 -c:a aac -b:a 128k -fflags +bitexact -f matroska /out/{name}.mkv && "
        "ffmpeg -nostdin -v error -display_rotation:v:0 90 -i /out/{name}.mkv -map 0 -c copy -tag:v hvc1 "
        "-metadata creation_time=2026-12-01T10:00:00Z -fflags +bitexact -movflags +faststart /out/{name}.mov && "
        "rm /out/{name}.mkv")


def clips(folder: Path, image, lengths):
    """Portrait HDR HEVC phone-style clips (10-bit HLG, rotation 90, AAC), made with the media worker's ffmpeg."""
    script = " && ".join(CLIP.format(seed=i + 1, tone=220 + 40 * i, seconds=s, name=f"clip{i}")
                         for i, s in enumerate(lengths))
    user = ["-u", f"{os.getuid()}:{os.getgid()}"] if hasattr(os, "getuid") else []
    p = subprocess.run(["docker", "run", "--rm", "--network=none", "--entrypoint", "sh", *user,
                        "-v", f"{folder}:/out", image, "-ec", script],
                       capture_output=True, text=True)
    if p.returncode:
        raise RuntimeError(f"Clip generation failed: {p.stderr.strip()}")
    return [folder / f"clip{i}.mov" for i in range(len(lengths))]


def photos(folder: Path, indices):
    paths = []
    for i in indices:
        paths.append(folder / f"{i}.jpg")
        paths[-1].write_bytes(fixture(i)[1])
    return paths


def dataset(folder: Path, case, media=None):
    if case in ("idle", "idle-media"):
        return []
    if case == "video":
        return clips(folder, media, [10] * 6)
    if case == "video-isolation":
        made = clips(folder, media, [60] + [3] * 12)
        large = [39, 40, 41]
        return [made[0], *made[1:7], *photos(folder, [i + 42 * k for k in range(2) for i in large]),
                *made[7:], *photos(folder, [i + 42 * k for k in range(2, 4) for i in large])]
    if case == "stream":
        path = folder / "stream.bin"
        with path.open("wb") as f:
            f.truncate(GIB)
        return [path]
    if case == "library":
        path = folder / "entry.bin"
        path.write_bytes(bytes(1024))
        return [path] * 10000
    indices = {"unique": range(420), "identical": [0] * 420, "smoke": [0, 20, 24, 27],
               "photos": list(range(39, 42)) * 10}.get(case, list(range(42)) * 10)
    paths = {}
    for i in dict.fromkeys(indices):
        ext, data = fixture(i)
        paths[i] = folder / f"{i}.{ext}"
        paths[i].write_bytes(data)
    return [paths[i] for i in indices]


def manifest(paths):
    files = {}
    for path in dict.fromkeys(paths):
        with path.open("rb") as f:
            files[path.name] = hashlib.file_digest(f, "sha256").hexdigest()
    return dict(sha256=files, count=len(paths), bytes=sum(p.stat().st_size for p in paths))
