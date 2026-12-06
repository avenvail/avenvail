#!/usr/bin/env bash
set -euo pipefail

script=$(cd "$(dirname "$0")" && pwd)/release-tags.sh
repo=$(mktemp -d)
trap 'rm -rf "$repo"' EXIT
cd "$repo"
git init -q
git -c user.name=t -c user.email=t@t commit -q --allow-empty -m init
for t in v0.8.0 v0.8.1 v0.9.0 v0.9.1 v0.9.2 v0.10.0-rc.1 v0.10.0-beta v1.0; do git tag "$t"; done

failed=0
expect() {
	local actual
	actual=$(bash "$script" "$1" | tr '\n' ' ')
	if [ "$actual" != "$2 " ]; then
		echo "FAIL $1: expected '$2', got '$actual'"
		failed=1
	fi
}

expect v0.9.2 "minor=true latest=true"
expect v0.9.1 "minor=false latest=false"
expect v0.8.1 "minor=true latest=false"
expect v0.8.0 "minor=false latest=false"
expect v0.10.0-rc.1 "minor=false latest=false"
git tag v0.10.0
expect v0.10.0 "minor=true latest=true"
expect v0.9.2 "minor=true latest=false"

exit $failed
