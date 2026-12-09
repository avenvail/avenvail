#!/usr/bin/env bash
# Starts the Avenvail image the ways the home server templates do and checks who owns /data.
# Usage: scripts/check-image-start.sh <image>
set -euo pipefail
image=${1:?usage: check-image-start.sh <image>}
work=$(mktemp -d)
names=()
cleanup() { docker rm -f "${names[@]}" >/dev/null 2>&1 || true; docker volume rm avenvail-start-check >/dev/null 2>&1 || true; sudo rm -rf "$work"; }
trap cleanup EXIT

fail() { echo "image start: $*" >&2; exit 1; }

start() {
	local name=$1; shift
	names+=("$name")
	docker run -d --name "$name" -e Avenvail__BaseUrl=http://localhost:8080 "$@" "$image" >/dev/null
	for _ in $(seq 60); do
		case $(docker inspect -f '{{.State.Health.Status}}' "$name") in
			healthy) return ;;
			unhealthy) break ;;
		esac
		sleep 2
	done
	docker logs "$name" >&2
	fail "$name did not become healthy"
}

process_ids() { docker exec "$1" sh -c 'stat -c %u:%g /proc/1'; }

# Default: the image's own user, with a named volume as compose.yaml uses.
start avenvail-default -v avenvail-start-check:/data
[[ $(process_ids avenvail-default) == 1654:1654 ]] || fail "default start should run as 1654:1654"

# Unraid and CasaOS: started as root with a host folder Docker created as root.
sudo install -d -o root -g root "$work/data" "$work/backups"
start avenvail-puid --user 0:0 -e PUID=99 -e PGID=100 -v "$work/data:/data" -v "$work/backups:/backups"
[[ $(process_ids avenvail-puid) == 99:100 ]] || fail "PUID=99 PGID=100 should run as 99:100"
[[ -z $(sudo find "$work" -mindepth 1 \( ! -user 99 -o ! -group 100 \)) ]] || fail "/data and /backups should belong to 99:100"
docker rm -f avenvail-puid >/dev/null

# The same folder later started as root without PUID goes back to the image's user.
start avenvail-root --user 0:0 -v "$work/data:/data" -v "$work/backups:/backups"
[[ $(process_ids avenvail-root) == 1654:1654 ]] || fail "root start without PUID should run as 1654:1654"
[[ $(docker exec avenvail-root sh -c 'grep ^CapEff /proc/1/status') == *0000000000000000 ]] || fail "Avenvail should keep no capabilities"

if docker run --rm --user 0:0 -e PUID=nobody "$image" 2>/dev/null; then fail "a non-numeric PUID should be refused"; fi
echo "image start OK"
