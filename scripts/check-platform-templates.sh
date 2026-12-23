#!/usr/bin/env bash
# Validates the home server templates in deployments/ (Unraid, CasaOS).
set -euo pipefail
cd "$(dirname "$0")/.."

fail() { echo "templates: $*" >&2; exit 1; }
image=ghcr.io/avenvail/avenvail:latest

# Unraid: Community Applications template and repository profile.
python3 - "$image" <<'PY' || fail "Unraid template is invalid (see above)"
import os, sys, xml.etree.ElementTree as ET
image = sys.argv[1]
root = ET.parse("deployments/unraid/templates/avenvail.xml").getroot()
errors = []
def text(tag):
    return (root.findtext(tag) or "").strip()
if root.tag != "Container" or root.get("version") != "2":
    errors.append("root must be <Container version=\"2\">")
for tag in ("Name", "Overview", "Category", "Support", "Project", "WebUI", "TemplateURL", "Icon"):
    if not text(tag): errors.append(f"<{tag}> is empty")
if text("Repository") != image: errors.append(f"<Repository> must be {image}")
if text("Network") != "bridge": errors.append("<Network> must be bridge")
if text("Privileged") != "false": errors.append("<Privileged> must be false")
if text("ExtraParams") != "--user 0:0": errors.append("<ExtraParams> must be --user 0:0 so the entrypoint can hand /data to PUID:PGID")
configs = {c.get("Target"): c for c in root.findall("Config")}
def need(target, kind, value=None, required="true"):
    c = configs.get(target)
    if c is None: errors.append(f"missing Config for {target}"); return
    if c.get("Type") != kind: errors.append(f"{target} must be Type={kind}")
    if c.get("Required") != required: errors.append(f"{target} must be Required={required}")
    if value is not None and (c.text or "") != value: errors.append(f"{target} value must be {value!r}")
    for attr in ("Name", "Default", "Mode", "Description", "Display", "Mask"):
        if c.get(attr) is None: errors.append(f"{target} lacks the {attr} attribute")
need("8080", "Port", "8456")
if configs.get("8080") is not None and configs["8080"].get("Default") != "8456": errors.append("8080 Default must be 8456")
need("Avenvail__BaseUrl", "Variable", "")
need("/data", "Path", "/mnt/user/appdata/avenvail")
need("/backups", "Path")
need("PUID", "Variable", "99")
need("PGID", "Variable", "100")
for path in ("deployments/unraid/ca_profile.xml",):
    profile = ET.parse(path).getroot()
    if profile.tag != "CommunityApplications" or not (profile.findtext("Profile") or "").strip():
        errors.append("ca_profile.xml needs a non-empty <Profile> in <CommunityApplications>")
prefix = "https://raw.githubusercontent.com/avenvail/avenvail/main/"
for el in [root.find("Icon"), *root.findall("Screenshot"), profile.find("Icon")]:
    url = (el.text or "").strip()
    if url.startswith(prefix) and not os.path.isfile(url[len(prefix):]):
        errors.append(f"{url} points at a file that is not in the repository")
for name, worker_image, port, token in (("avenvail-ocr", "ghcr.io/avenvail/avenvail-ocr:latest", "8457", "OCR_TOKEN"),
                                       ("avenvail-media", "ghcr.io/avenvail/avenvail-media:latest", "8458", "MEDIA_TOKEN"),
                                       ("avenvail-transcribe", "ghcr.io/avenvail/avenvail-transcribe:latest", "8459", "TRANSCRIBE_TOKEN")):
    w = ET.parse(f"deployments/unraid/templates/{name}.xml").getroot()
    wconfigs = {c.get("Target"): c for c in w.findall("Config")}
    if (w.findtext("Repository") or "").strip() != worker_image: errors.append(f"{name}: <Repository> must be {worker_image}")
    if (w.findtext("TemplateURL") or "").strip() != f"https://raw.githubusercontent.com/avenvail/unraid-templates/main/templates/{name}.xml":
        errors.append(f"{name}: <TemplateURL> must point at its copy in avenvail/unraid-templates")
    if "--read-only" not in (w.findtext("ExtraParams") or ""): errors.append(f"{name}: <ExtraParams> must include --read-only")
    if w.find("WebUI") is not None: errors.append(f"{name}: workers have no web interface, so no <WebUI>")
    p = wconfigs.get("8080")
    if p is None or p.get("Type") != "Port" or p.get("Default") != port or (p.text or "") != port: errors.append(f"{name}: container port 8080 must default to host port {port}")
    t = wconfigs.get(token)
    if t is None or t.get("Required") != "true" or t.get("Mask") != "true" or (t.text or ""): errors.append(f"{name}: {token} must be required, masked and empty")
for e in errors: print("unraid:", e, file=sys.stderr)
sys.exit(1 if errors else 0)
PY

# CasaOS / ZimaOS: compose file with x-casaos metadata.
casaos=$(cd deployments/casaos && PUID=1000 PGID=1000 docker compose -f docker-compose.yml config --format json)
jq -e --arg image "$image" '.services.avenvail.image == $image' <<< "$casaos" >/dev/null || fail "casaos image must be $image"
jq -e '.services.avenvail.user == "0:0" and .services.avenvail.environment.PUID == "1000" and .services.avenvail.environment.PGID == "1000"' <<< "$casaos" >/dev/null \
	|| fail "casaos must start as 0:0 with PUID: \$PUID and PGID: \$PGID"
jq -e '.services.avenvail.ports == [{"mode": "ingress", "target": 8080, "published": "8456", "protocol": "tcp"}] and ."x-casaos".port_map == "8456"' <<< "$casaos" >/dev/null \
	|| fail "casaos must publish container port 8080 on host port 8456 and set port_map to match"
jq -e '[.services.avenvail.volumes[] | select(.type == "bind" and (.source | startswith("/DATA/AppData/avenvail/")))] | map(.target) | sort == ["/backups", "/data"]' <<< "$casaos" >/dev/null \
	|| fail "casaos must bind /data and /backups under /DATA/AppData/avenvail/"
jq -e '."x-casaos" as $x
	| ($x.id | test("^[a-z0-9_-]+(\\.[a-z0-9_-]+)+$"))
	and ($x.main as $m | .services | has($m))
	and ($x.port_map | type == "string")
	and ($x.index | type == "string")
	and ([$x.title, $x.tagline, $x.description, $x.tips.before_install] | all(type == "object" and has("en_US")))
	and (["Media", "Productivity", "Home", "Networking", "AI", "Finance", "Social", "Developer", "Others"] | index($x.category) != null)' <<< "$casaos" >/dev/null \
	|| fail "casaos x-casaos block is missing a required field or has the wrong type"
for f in $(jq -r '."x-casaos" | .thumbnail, .screenshot_link[]' <<< "$casaos") icon.svg; do
	[[ -f "deployments/casaos/$f" ]] || fail "casaos asset $f is missing"
done

echo "platform templates OK"
