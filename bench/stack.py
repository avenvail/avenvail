"""Disposable Docker fixtures. No caller-supplied host, credentials or volume."""
import contextlib
import http.client
import json
import os
import secrets
import subprocess
import threading
import time
from http.cookies import SimpleCookie
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def docker(*args, env=None):
    p = subprocess.run(["docker", *args], capture_output=True, text=True, env=env)
    if p.returncode:
        raise RuntimeError(f"Docker {args[0]} failed: {p.stderr.strip()}")
    return p.stdout.strip()


def image_info(image):
    info = json.loads(docker("image", "inspect", image))[0]
    labels = info["Config"]["Labels"] or {}
    return dict(image=image, digest=info["Id"], revision=labels.get("org.opencontainers.image.revision"))


class Client:
    def __init__(self, port):
        self.port = port
        self.cookie = ""
        self.local = threading.local()

    def api(self, route, data=None):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        try:
            conn.request("GET" if data is None else "POST", "/api/v1/" + route,
                         None if data is None else json.dumps(data),
                         {"Content-Type": "application/json", "Cookie": self.cookie, "X-Avenvail-Request": "1",
                          "Origin": "http://localhost:8080", "Host": "localhost:8080"})
            response = conn.getresponse()
            body = response.read()
            if response.status >= 300:
                raise RuntimeError(f"{route.split('?')[0]} returned HTTP {response.status}")
            cookies = SimpleCookie()
            for key, value in response.getheaders():
                if key.lower() == "set-cookie":
                    cookies.load(value)
            if cookies:
                self.cookie = "; ".join(f"{k}={v.value}" for k, v in cookies.items())
            return json.loads(body) if body else None
        finally:
            conn.close()

    def setup(self, secret, ocr=None, media=None, case=None):
        for _ in range(120):
            try:
                if self.api("setup")["required"]:
                    break
            except (OSError, http.client.HTTPException, RuntimeError):
                pass
            time.sleep(.5)
        else:
            raise RuntimeError("Fresh container did not reach setup")
        self.api("setup", dict(bootstrapSecret=secret, userName="bench",
                               password=secrets.token_hex(20) + "Aa!9"))
        self.token = self.api("tokens", dict(name="bench", scopes=["upload:create", "shares:create"]))["token"]
        if ocr:
            connection = self.api("connections", dict(
                name="bench", typeId="avenvail.ocr.worker", presetId="avenvail-ocr",
                settings=dict(url="http://avenvail-ocr:8080", apiKey=ocr, defaultLanguage="eng")))
            template = ROOT / "workflow-library/make-images-searchable/template.json"
            definition = json.loads(template.read_text(encoding="utf8"))["definition"]
            step = next(s for s in definition["steps"] if s["id"] == "ocr")
            step["settings"]["connection"] = {"id": connection["id"]}
            workflow = self.api("workflows", dict(name="bench", definition=definition))
            self.publish(workflow["id"])
        if media:
            connection = self.api("connections", dict(
                name="bench", typeId="avenvail.media.worker", presetId="avenvail-media",
                settings=dict(url="http://avenvail-media:8080", apiKey=media)))
            compress = dict(id="compress", type="avenvail.media.compress-video@1",
                            settings=dict(connection={"id": connection["id"]}))
            if case == "video":
                resize = dict(id="resize", type="avenvail.media.resize-video@1",
                              settings=dict(content={"ref": "trigger.content"}, maxHeight=720))
                rate = dict(id="rate", type="avenvail.media.change-frame-rate@1",
                            settings=dict(content={"ref": "steps.resize.content"}, maxFrameRate=24))
                compress["settings"]["content"] = {"ref": "steps.rate.content"}
                definition = dict(schemaVersion=1, kind="intake", steps=[resize, rate, compress, dict(
                    id="save", type="avenvail.core.save-file@1",
                    settings=dict(content={"ref": "steps.compress.content"}, primary=True))],
                    trigger=dict(type="avenvail.core.file-received@1", settings=dict(mimeTypes=["video/*"])),
                    edges=[{"from": "trigger", "to": "resize"}, {"from": "resize", "to": "rate"},
                           {"from": "rate", "to": "compress"}, {"from": "compress", "to": "save"}])
            else:
                compress["settings"].update(quality="higher", speed="slow")
                definition = dict(schemaVersion=1, kind="library", steps=[compress],
                                  trigger=dict(type="avenvail.core.manual@1"),
                                  edges=[{"from": "trigger", "to": "compress"}])
            self.workflow = self.api("workflows", dict(name="bench", definition=definition))["id"]
            self.publish(self.workflow)

    def encode_job(self, run_id):
        """The media worker's own status of a run's Compress encode, found by its idempotency key."""
        port, token = self.media
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=30)
        try:
            conn.request("GET", f"/v1/jobs?key={run_id.replace('-', '')}:compress:g1", headers={"Authorization": "Bearer " + token})
            response = conn.getresponse()
            body = response.read()
            return json.loads(body) if response.status == 200 else None
        finally:
            conn.close()

    def publish(self, workflow):
        for action in ["publish", "enable"]:
            self.api(f"workflows/{workflow}/{action}", {})

    def upload(self, item):
        i, path = item
        prefix = (f'--bench\r\nContent-Disposition: form-data; name="file"; filename="sample{i}{path.suffix}"'
                  '\r\nContent-Type: application/octet-stream\r\n\r\n').encode()
        suffix = b"\r\n--bench--\r\n"
        size = path.stat().st_size
        start = time.perf_counter()
        status, link, file_id = 0, False, None
        try:
            if not getattr(self.local, "conn", None):
                self.local.conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=300)
            c = self.local.conn
            c.putrequest("POST", "/api/v1/uploads")
            c.putheader("Authorization", "Bearer " + self.token)
            c.putheader("Content-Type", "multipart/form-data; boundary=bench")
            c.putheader("Content-Length", str(len(prefix) + size + len(suffix)))
            c.endheaders(prefix)
            with path.open("rb") as f:
                c.send(f)
            c.send(suffix)
            response = c.getresponse()
            body = response.read()
            status = response.status
            if status == 201:
                data = json.loads(body)
                link = bool(data.get("shareUrl") and data.get("url") == data["shareUrl"] + "/raw")
                file_id = data.get("id")
                if data.get("size") != size:
                    status = 0
        except (OSError, http.client.HTTPException, ValueError):
            self.local.conn = None
            status = 0
        return dict(index=i, fixture=path.name, status=status, link=link, id=file_id,
                    ms=round((time.perf_counter() - start) * 1000, 3))


@contextlib.contextmanager
def stack(image, worker, memory, diagnostics, cpus=4, media=None, case=None):
    with contextlib.ExitStack() as cleanup:
        network = docker("network", "create", "bench-" + secrets.token_hex(8))
        cleanup.callback(docker, "network", "rm", network)
        secret = secrets.token_hex(24)
        ocr_key = secrets.token_hex(24)
        media_key = secrets.token_hex(24)
        ids = {}
        for name, ref in (("ocr", worker), ("media", media), ("app", image)):
            if not ref:
                continue
            args = ["--network", network, "--cgroupns=private", f"--cpus={cpus}", "--memory", memory, "--memory-swap", memory]
            if name == "app":
                args += ["-p", "127.0.0.1::8080", "-e", "Avenvail__BaseUrl=http://localhost:8080",
                         "-e", "Avenvail__BootstrapSecret", "-e", "Avenvail__MaxUploadBytes=1073741824",
                         "-e", "Avenvail__Outbound__AllowedHosts__0=avenvail-ocr",
                         "-e", "Avenvail__Outbound__AllowedHosts__1=avenvail-media"]
            else:
                args += ["--network-alias", "avenvail-" + name, "-e", name.upper() + "_TOKEN"]
                if name == "media":
                    args += ["-p", "127.0.0.1::8080"]
            if diagnostics:
                args += ["-e", "DOTNET_STARTUP_HOOKS=/tmp/BenchHook.dll"]
            cid = docker("create", *args, ref, env=dict(os.environ, Avenvail__BootstrapSecret=secret,
                                                          OCR_TOKEN=ocr_key, MEDIA_TOKEN=media_key))
            cleanup.callback(docker, "rm", "-fv", cid)
            if diagnostics:
                docker("cp", str(ROOT / "bench/hook/bin/Release/net10.0/BenchHook.dll"), cid + ":/tmp/BenchHook.dll")
            docker("start", cid)
            ids[name] = cid
        port = int(docker("port", ids["app"], "8080/tcp").split(":")[-1])
        client = Client(port)
        if media:
            client.media = (int(docker("port", ids["media"], "8080/tcp").split(":")[-1]), media_key)
        client.setup(secret, ocr_key if worker else None, media_key if media else None, case)
        yield client, ids
