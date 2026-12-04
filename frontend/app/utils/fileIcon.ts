export function fileIcon(mimeType: string) {
	if (mimeType.startsWith('image/')) return 'i-lucide-file-image'
	if (mimeType.startsWith('video/')) return 'i-lucide-file-video'
	if (mimeType.startsWith('audio/')) return 'i-lucide-file-audio'
	if (isText(mimeType) || mimeType === 'application/pdf') return 'i-lucide-file-text'
	return 'i-lucide-file'
}

export const isText = (mimeType: string) =>
	mimeType.startsWith('text/') || /^application\/(json|xml)(;|$)/.test(mimeType)

export type PreviewKind = 'image' | 'video' | 'audio' | 'text' | 'none'

export function previewKind(mimeType: string): PreviewKind {
	if (/^image\/(png|jpeg|gif|webp|avif)$/.test(mimeType)) return 'image'
	if (/^video\/(mp4|webm)$/.test(mimeType)) return 'video'
	if (mimeType.startsWith('audio/')) return 'audio'
	if (isText(mimeType)) return 'text'
	return 'none'
}

const snippets = new Map<string, Promise<string | null>>()

/** The first bytes of a text file, decoded leniently. Cached per file for the session. */
export function textSnippet(id: string, url: string, bytes = 2048): Promise<string | null> {
	const key = `${id}:${bytes}`
	let pending = snippets.get(key)
	if (!pending) {
		pending = fetch(url, { headers: { Range: `bytes=0-${bytes - 1}` }, credentials: 'same-origin' })
			.then(async r => r.ok ? new TextDecoder().decode(await r.arrayBuffer()).replace(/\uFFFD$/, '') : null)
			.catch(() => null)
		pending.then((v) => { if (v === null) snippets.delete(key) })
		snippets.set(key, pending)
	}
	return pending
}

/** Where a file sits relative to the folder being viewed: a short path and the full one. */
export interface FileLocation {
	label: string
	full: string
}
