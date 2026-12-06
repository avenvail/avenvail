#!/usr/bin/env bash
# Prints which mutable image tags a release tag may move, from the repository's current tags:
#   minor=true   when it is the highest stable vX.Y.* tag of its minor version
#   latest=true  when it is the highest stable vX.Y.Z tag overall
set -euo pipefail

tag=${1:?usage: release-tags.sh vX.Y.Z}
minor=false
latest=false
if [[ "$tag" =~ ^v([0-9]+)\.([0-9]+)\.[0-9]+$ ]]; then
	stable=$(git tag --list 'v*.*.*' | grep -E '^v[0-9]+\.[0-9]+\.[0-9]+$' | sort -V || true)
	if [ "$tag" = "$(grep -E "^v${BASH_REMATCH[1]}\.${BASH_REMATCH[2]}\.[0-9]+$" <<<"$stable" | tail -n 1)" ]; then
		minor=true
	fi
	if [ "$tag" = "$(tail -n 1 <<<"$stable")" ]; then
		latest=true
	fi
fi
echo "minor=$minor"
echo "latest=$latest"
