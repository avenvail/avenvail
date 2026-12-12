#!/bin/sh
# Transcribes the fixture recordings through a running worker with the base model and checks what it heard.
# POSIX sh and curl only, so it runs in a curl container on a network with no way out.
# Usage: smoke.sh <worker url> <token> <fixtures folder>
set -eu
url=$1
token=$2
dir=$3

submit() {
	curl -sf -H "Authorization: Bearer $token" -H "Idempotency-Key: smoke-$1-$2" --data-binary @"$dir/$1" "$url/v1/jobs?$2" \
		| sed -n 's/.*"id":"\([0-9a-f]*\)".*/\1/p'
}

result() {
	id=$1
	i=0
	while :; do
		status=$(curl -sf -H "Authorization: Bearer $token" "$url/v1/jobs/$id")
		case "$status" in
			*'"state":"completed"'*) break ;;
			*'"state":"failed"'* | *'"state":"cancelled"'*) echo "$status" >&2; exit 1 ;;
		esac
		i=$((i + 1))
		if [ "$i" -ge 300 ]; then echo "timed out: $status" >&2; exit 1; fi
		sleep 1
	done
	curl -sf -H "Authorization: Bearer $token" "$url/v1/jobs/$id/result"
}

expect() {
	if printf '%s' "$2" | grep -Eiq "$3"; then
		echo "$1: ok"
	else
		echo "$1: expected /$3/ in $2" >&2
		exit 1
	fi
}

english=$(result "$(submit english.ogg model=base)")
expect "English" "$english" '"text":"[^"]*quick brown fox'
expect "English language" "$english" '"language":"en"'
expect "English word timings" "$english" '"words":\[\{"start":'

german=$(result "$(submit german.ogg model=base)")
expect "German language" "$german" '"language":"de","languageProbability":null,"outputLanguage":"de"'
expect "German text" "$german" '"text":"[^"]*Morgen'

translated=$(result "$(submit german.ogg 'model=base&translate=true')")
expect "Translation" "$translated" '"outputLanguage":"en"'
expect "Translated text" "$translated" '"text":"[^"]*(morning|quarter|customers|clients)'

silence=$(result "$(submit silence.ogg model=base)")
expect "No speech" "$silence" '^\{"text":"",'

video=$(result "$(submit video.mp4 model=base)")
expect "Video" "$video" '"text":"[^"]*quick brown fox'

code=$(curl -s -o /dev/null -w '%{http_code}' -H "Authorization: Bearer $token" -H "Idempotency-Key: smoke-turbo" \
	--data-binary @"$dir/german.ogg" "$url/v1/jobs?model=large-v3-turbo&translate=true")
expect "Turbo refuses translation" "$code" '^422$'
