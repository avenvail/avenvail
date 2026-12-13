#!/usr/bin/env bash
# Validates compose.yaml (the install file) and compose.dev.yaml with .env.example as .env.
set -euo pipefail
cd "$(dirname "$0")/.."

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp compose.yaml compose.dev.yaml .env.example "$work"/
mkdir -p "$work/deployments/dev" && touch "$work/deployments/dev/seaweedfs-s3.json"
cp deployments/transcribe/compose.cuda.yaml "$work/compose.cuda.yaml"
cp .env.example "$work/.env"
cd "$work"

fail() { echo "compose: $*" >&2; exit 1; }

install=$(docker compose -f compose.yaml --profile '*' config --format json)
docker compose -f compose.dev.yaml --profile '*' config --quiet

jq -e '[.services[] | select(.build)] | length == 0' <<< "$install" >/dev/null \
	|| fail "compose.yaml must use published images, not build:"
for service in avenvail avenvail-ocr avenvail-media avenvail-transcribe; do
	image=$(jq -r --arg s "$service" '.services[$s].image // ""' <<< "$install")
	[[ "$image" == "ghcr.io/avenvail/$service:latest" ]] || fail "$service image is '$image', expected ghcr.io/avenvail/$service:latest"
done
jq -e '.services | keys == ["avenvail", "avenvail-media", "avenvail-ocr", "avenvail-transcribe"]' <<< "$install" >/dev/null \
	|| fail "compose.yaml should only hold avenvail and its optional workers; development services go in compose.dev.yaml"
jq -e '.services["avenvail-media"] | .read_only and (.cap_drop == ["ALL"]) and (.ports == null) and ([.volumes[] | select(.target == "/scratch")] | length == 1)' <<< "$install" >/dev/null \
	|| fail "avenvail-media must be read-only, drop all capabilities, publish no port and keep /scratch on a volume"
jq -e '.services["avenvail-transcribe"] | .read_only and (.cap_drop == ["ALL"]) and (.ports == null) and (.profiles == ["transcribe"])
	and ([.volumes[] | select(.type == "volume" and (.target == "/models" or .target == "/scratch"))] | length == 2)' <<< "$install" >/dev/null \
	|| fail "avenvail-transcribe must be read-only in the transcribe profile, drop all capabilities, publish no port and keep /models and /scratch on volumes"
cuda=$(docker compose -f compose.yaml -f compose.cuda.yaml --profile transcribe config --format json)
jq -e '.services["avenvail-transcribe"] | (.image == "ghcr.io/avenvail/avenvail-transcribe:latest-cuda") and (.deploy.resources.reservations.devices[0].driver == "nvidia")' <<< "$cuda" >/dev/null \
	|| fail "deployments/transcribe/compose.cuda.yaml must switch avenvail-transcribe to :latest-cuda and reserve an NVIDIA GPU"
jq -e '[.services.avenvail.volumes[] | select(.type == "bind")] | length == 0' <<< "$install" >/dev/null \
	|| fail "compose.yaml should not need host folders owned by UID 1654; use named volumes"
for target in /data /backups; do
	jq -e --arg t "$target" '[.services.avenvail.volumes[] | select(.type == "volume" and .target == $t)] | length == 1' <<< "$install" >/dev/null \
		|| fail "compose.yaml must mount a named volume at $target"
done

echo "compose files OK"
