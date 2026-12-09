#!/usr/bin/env bash
# Validates the home server templates in deployments/ (Unraid, CasaOS, Cosmos).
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
need("8080", "Port", "8080")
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
for e in errors: print("unraid:", e, file=sys.stderr)
sys.exit(1 if errors else 0)
PY

# CasaOS / ZimaOS: compose file with x-casaos metadata.
casaos=$(cd deployments/casaos && PUID=1000 PGID=1000 docker compose -f docker-compose.yml config --format json)
jq -e --arg image "$image" '.services.avenvail.image == $image' <<< "$casaos" >/dev/null || fail "casaos image must be $image"
jq -e '.services.avenvail.user == "0:0" and .services.avenvail.environment.PUID == "1000" and .services.avenvail.environment.PGID == "1000"' <<< "$casaos" >/dev/null \
	|| fail "casaos must start as 0:0 with PUID: \$PUID and PGID: \$PGID"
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

# Cosmos: servapp folder as cosmos-servapps-official expects it.
cosmos=deployments/cosmos
jq -e --arg image "$image" '([.name, .description, .longDescription, .tags, .repository, .image, .supported_architectures] | all(. != null))
	and .image == $image and (.supported_architectures | sort == ["amd64", "arm64"])' "$cosmos/description.json" >/dev/null \
	|| fail "cosmos description.json is missing a required field"
jq -e --arg image "$image" '.services["{ServiceName}"] as $s
	| $s.image == $image
	and ([$s.volumes[] | select(.type == "volume")] | map(.target) | sort == ["/backups", "/data"])
	and ($s.environment | any(startswith("Avenvail__BaseUrl=")))
	and ($s.routes[0].target == "http://{ServiceName}:8080")
	and ($s.labels["cosmos-icon"] | endswith("/servapps/Avenvail/icon.png"))' "$cosmos/cosmos-compose.json" >/dev/null \
	|| fail "cosmos cosmos-compose.json must use $image, named /data and /backups volumes, BaseUrl and a route to port 8080"
[[ -f "$cosmos/icon.png" && -f "$cosmos/screenshots/1.png" ]] || fail "cosmos needs icon.png and screenshots/1.png"

echo "platform templates OK"
