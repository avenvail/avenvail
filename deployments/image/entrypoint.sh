#!/bin/bash
# bash, not dash: dash drops variables whose names contain a dot, such as Logging__LogLevel__Microsoft.AspNetCore.
# Started as root (--user 0:0): give /data and /backups to PUID:PGID
# (default the image's app user), then run Avenvail as that user. Otherwise run as the current user.
set -eu

if [ "$(id -u)" = 0 ]; then
	uid=${PUID:-$APP_UID}
	gid=${PGID:-$uid}
	case "$uid$gid" in
		*[!0-9]*) echo "avenvail: PUID and PGID must be numbers" >&2; exit 64 ;;
	esac
	if [ "$uid" != 0 ]; then
		for dir in /data /backups; do
			if [ -d "$dir" ]; then
				find "$dir" -xdev \( ! -user "$uid" -o ! -group "$gid" \) -exec chown -h "$uid:$gid" {} +
			fi
		done
		if [ "$uid" = "$APP_UID" ]; then export HOME=/home/app; else export HOME=/tmp; fi
		exec setpriv --reuid="$uid" --regid="$gid" --clear-groups --no-new-privs -- dotnet Avenvail.Api.dll "$@"
	fi
fi

exec dotnet Avenvail.Api.dll "$@"
