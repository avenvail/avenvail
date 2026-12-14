#!/usr/bin/env bash
# Starts the Avenvail image as its own user and as root with PUID/PGID, and checks who owns /data and that the health check works.
# Usage: scripts/check-image-start.sh <image>
set -euo pipefail
image=${1:?usage: check-image-start.sh <image>}
run_id=avenvail-start-check-$$-$RANDOM
work=$(mktemp -d)
containers=()
volumes=()
cleanup() {
	if ((${#containers[@]})); then docker rm -f "${containers[@]}" >/dev/null 2>&1 || true; fi
	if ((${#volumes[@]})); then docker volume rm "${volumes[@]}" >/dev/null 2>&1 || true; fi
	sudo rm -rf "$work"
}
trap cleanup EXIT

fail() { echo "image start: $*" >&2; exit 1; }

# start <name> [docker run args...]: starts $run_id-<name>, records it, waits until healthy.
start() {
	local name=$run_id-$1; shift
	docker run -d --name "$name" -e Avenvail__BaseUrl=http://localhost:8080 -e "$dotted_env" "$@" "$image" >/dev/null || fail "could not start $name"
	containers+=("$name")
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

process_ids() { docker exec "$run_id-$1" sh -c 'stat -c %u:%g /proc/1'; }

dotted_env=Logging__LogLevel__Microsoft.AspNetCore=Warning
keeps_dotted_env() {
	docker exec --user "$(process_ids "$1")" "$run_id-$1" cat /proc/1/environ | tr '\0' '\n' | grep -qxF "$dotted_env" \
		|| fail "$1 start dropped $dotted_env"
}

# Default: the image's own user, with a named volume as compose.yaml uses.
docker volume create "$run_id-data" >/dev/null && volumes+=("$run_id-data")
start default -v "$run_id-data:/data"
[[ $(process_ids default) == 1654:1654 ]] || fail "default start should run as 1654:1654"
keeps_dotted_env default
if docker exec -e ASPNETCORE_HTTP_PORTS=9 "$run_id-default" avenvail-healthcheck; then fail "the health check should fail when nothing listens"; fi
docker exec -e "ASPNETCORE_HTTP_PORTS= ; 8080" "$run_id-default" avenvail-healthcheck || fail "the health check should skip empty port entries"

start port -e ASPNETCORE_HTTP_PORTS=9090
docker rm -f "$run_id-port" >/dev/null

# Started as root with host folders Docker created as root (as on Unraid or CasaOS).
sudo install -d -o root -g root "$work/data" "$work/backups"
start puid --user 0:0 -e PUID=99 -e PGID=100 -v "$work/data:/data" -v "$work/backups:/backups"
[[ $(process_ids puid) == 99:100 ]] || fail "PUID=99 PGID=100 should run as 99:100"
keeps_dotted_env puid
[[ -z $(sudo find "$work" -mindepth 1 \( ! -user 99 -o ! -group 100 \)) ]] || fail "/data and /backups should belong to 99:100"
docker rm -f "$run_id-puid" >/dev/null

# The same folder later started as root without PUID goes back to the image's user.
start root --user 0:0 -v "$work/data:/data" -v "$work/backups:/backups"
[[ $(process_ids root) == 1654:1654 ]] || fail "root start without PUID should run as 1654:1654"
[[ $(docker exec "$run_id-root" sh -c 'grep ^CapEff /proc/1/status') == *0000000000000000 ]] || fail "Avenvail should keep no capabilities"

if docker run --rm --user 0:0 -e PUID=nobody "$image" 2>/dev/null; then fail "a non-numeric PUID should be refused"; fi
echo "image start OK"
