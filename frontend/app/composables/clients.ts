import type { InstanceInfo } from './useApi'

export type UploadClient = 'sharex' | 'ishare' | 'flameshot' | 'spectacle' | 'script' | 'curl'

export interface ClientInfo {
	id: UploadClient
	icon: string
	/** Number of setup steps under clients.<id>.steps in the locale file. */
	steps: number
}

export const uploadClients: ClientInfo[] = [
	{ id: 'sharex', icon: 'i-lucide-monitor', steps: 4 },
	{ id: 'ishare', icon: 'i-lucide-laptop', steps: 3 },
	{ id: 'flameshot', icon: 'i-lucide-flame', steps: 3 },
	{ id: 'spectacle', icon: 'i-lucide-camera', steps: 3 },
	{ id: 'script', icon: 'i-lucide-terminal', steps: 3 },
	{ id: 'curl', icon: 'i-lucide-square-terminal', steps: 1 },
]

export interface ClientConfig {
	fileName: string
	content: string
	type: string
}

const host = (info: InstanceInfo) => new URL(info.baseUrl).hostname

/** Which link a client copies after an upload: the file itself, or its share page with the owner's link preview. */
export type CopiedLink = 'file' | 'page'

/** The upload response property holding that link. */
export const responseLinkField = (link: CopiedLink) => link === 'page' ? 'shareUrl' : 'url'

export function iscu(info: InstanceInfo, token: string, link: CopiedLink = 'file') {
	return {
		name: `Avenvail (${new URL(info.baseUrl).host})`,
		requestURL: info.uploadUrl,
		headers: { Authorization: `Bearer ${token}` },
		fileFormName: 'file',
		requestBodyType: 'multipartFormData',
		responseURL: `{{${responseLinkField(link)}}}`,
	}
}

const shellQuote = (value: string) => `'${value.replaceAll('\'', '\'\\\'\'')}'`

const scriptHelpers = (field: string) => `upload() {
	local f body link
	f=$(printf '%s' "$1" | sed 's/[\\\\"]/\\\\&/g')
	body=$(curl -fsS -H "Authorization: Bearer $AVENVAIL_TOKEN" -F "file=@\\"$f\\"" "$AVENVAIL_URL") || return 1
	if ! link=$(printf '%s' "$body" | json_url) || [ -z "$link" ]; then
		echo "Unexpected response from Avenvail: $body" >&2
		return 1
	fi
	printf '%s' "$link"
}

json_url() {
	if command -v jq >/dev/null; then jq -er '.${field} | select(type == "string" and . != "")'
	elif command -v python3 >/dev/null; then python3 -c 'import json, sys; u = json.load(sys.stdin)["${field}"]; assert isinstance(u, str) and u; print(u)' 2>/dev/null
	elif command -v osascript >/dev/null; then osascript -l JavaScript -e 'function run(argv) { const u = JSON.parse(argv[0]).${field}; if (typeof u !== "string" || !u) throw new Error("no url"); return u }' "$(cat)" 2>/dev/null
	else return 1
	fi
}

require_tools() {
	if ! command -v curl >/dev/null || ! { command -v jq || command -v python3 || command -v osascript; } >/dev/null; then
		echo "This script needs curl, and jq or python3 to read Avenvail's response." >&2
		notify "Avenvail can't upload" "Install curl, and jq or python3"
		exit 1
	fi
}

copy() {
	if command -v pbcopy >/dev/null; then pbcopy
	elif [ -n "\${WAYLAND_DISPLAY:-}" ] && command -v wl-copy >/dev/null; then wl-copy
	elif command -v xclip >/dev/null; then xclip -selection clipboard
	else cat >/dev/null
	fi
}

notify() {
	if command -v notify-send >/dev/null; then notify-send -a Avenvail "$1" "$2"
	elif command -v osascript >/dev/null; then osascript -e 'on run argv' -e 'display notification (item 2 of argv) with title (item 1 of argv)' -e 'end run' "$1" "$2"
	fi
}`

const captures: Record<'flameshot' | 'spectacle', string> = {
	flameshot: 'flameshot gui --raw > "$file"',
	spectacle: 'spectacle --background --nonotify --region --output "$file"',
}

/** A bash script that captures a region with Flameshot or Spectacle, or uploads the files it is given, and copies the links. */
export function uploadScript(info: InstanceInfo, token: string, tool: 'flameshot' | 'spectacle' | 'script', link: CopiedLink = 'file') {
	const head = `#!/usr/bin/env bash
# Uploads to Avenvail at ${host(info)}. The token below can upload files: keep this script private.
set -euo pipefail
AVENVAIL_URL=${shellQuote(info.uploadUrl)}
AVENVAIL_TOKEN=${shellQuote(token)}

${scriptHelpers(responseLinkField(link))}

require_tools
`
	if (tool === 'script') {
		return `${head}
[ $# -gt 0 ] || { echo "Usage: $0 FILE..." >&2; exit 2; }
links=()
for f in "$@"; do
	if ! link=$(upload "$f"); then
		notify "Upload failed" "$(basename "$f")"
		exit 1
	fi
	echo "$link"
	links+=("$link")
done
(IFS=$'\\n'; printf '%s' "\${links[*]}") | copy
notify "Uploaded to Avenvail" "\${links[\${#links[@]}-1]}"
`
	}
	return `${head}
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
file="$dir/screenshot-$(date +%Y%m%d-%H%M%S).png"
${captures[tool]}
[ -s "$file" ] || exit 0
if ! link=$(upload "$file"); then
	notify "Upload failed" "Avenvail didn't accept the screenshot"
	exit 1
fi
printf '%s' "$link" | copy
notify "Uploaded to Avenvail" "$link"
`
}

export function clientConfig(client: UploadClient, info: InstanceInfo, token: string, link: CopiedLink = 'file'): ClientConfig | null {
	switch (client) {
		case 'sharex':
			return { fileName: `avenvail-${host(info)}.sxcu`, content: JSON.stringify(sxcu(info, token, link), null, 2), type: 'application/json' }
		case 'ishare':
			return { fileName: `avenvail-${host(info)}.iscu`, content: JSON.stringify(iscu(info, token, link), null, 2), type: 'application/json' }
		case 'flameshot':
		case 'spectacle':
			return { fileName: `avenvail-${client}.sh`, content: uploadScript(info, token, client, link), type: 'text/x-shellscript' }
		case 'script':
			return { fileName: 'avenvail-upload.sh', content: uploadScript(info, token, 'script', link), type: 'text/x-shellscript' }
		case 'curl':
			return null
	}
}

/** The ShareX URL shortener config; only tokens that can create links can shorten. */
export function shortenerConfig(info: InstanceInfo, token: string): ClientConfig {
	return { fileName: `avenvail-${host(info)}-short-links.sxcu`, content: JSON.stringify(sxcuShortener(info, token), null, 2), type: 'application/json' }
}

export function downloadText({ fileName, content, type }: ClientConfig) {
	const url = URL.createObjectURL(new Blob([content], { type }))
	const a = document.createElement('a')
	a.href = url
	a.download = fileName
	a.click()
	setTimeout(() => URL.revokeObjectURL(url), 1000)
}
