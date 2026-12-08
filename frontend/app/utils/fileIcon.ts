export type DocumentType = 'word' | 'spreadsheet' | 'presentation' | 'ebook' | 'email'

const ooxml = 'application/vnd.openxmlformats-officedocument.'
const odf = 'application/vnd.oasis.opendocument.'

const documentTypes: Record<string, DocumentType> = {
	[`${ooxml}wordprocessingml.document`]: 'word',
	'application/msword': 'word',
	[`${odf}text`]: 'word',
	'application/rtf': 'word',
	'text/rtf': 'word',
	[`${ooxml}spreadsheetml.sheet`]: 'spreadsheet',
	'application/vnd.ms-excel': 'spreadsheet',
	[`${odf}spreadsheet`]: 'spreadsheet',
	'text/csv': 'spreadsheet',
	'text/tab-separated-values': 'spreadsheet',
	[`${ooxml}presentationml.presentation`]: 'presentation',
	'application/vnd.ms-powerpoint': 'presentation',
	[`${odf}presentation`]: 'presentation',
	'application/epub+zip': 'ebook',
	'message/rfc822': 'email',
}

/** Formats whose text the server reads on upload; the old binary Office formats aren't among them. */
const readableDocuments = new Set([
	`${ooxml}wordprocessingml.document`,
	`${ooxml}spreadsheetml.sheet`,
	`${ooxml}presentationml.presentation`,
	`${odf}text`,
	`${odf}spreadsheet`,
	`${odf}presentation`,
	'application/rtf',
	'text/rtf',
	'application/epub+zip',
	'message/rfc822',
])

const baseType = (mimeType: string) => mimeType.split(';', 1)[0]!.trim().toLowerCase()

export function documentType(mimeType: string): DocumentType | null {
	return documentTypes[baseType(mimeType)] ?? null
}

export const isWordDocument = (mimeType: string) => baseType(mimeType) === `${ooxml}wordprocessingml.document`

const archives = /^application\/(zip|x-zip-compressed|x-7z-compressed|x-rar-compressed|vnd\.rar|x-tar|gzip|x-gzip|x-bzip2|x-xz|zstd)$/

const documentIcons: Record<DocumentType, string> = {
	word: 'i-lucide-file-type',
	spreadsheet: 'i-lucide-file-spreadsheet',
	presentation: 'i-lucide-presentation',
	ebook: 'i-lucide-book-open-text',
	email: 'i-lucide-mail',
}

export function fileIcon(mimeType: string) {
	if (mimeType.startsWith('image/')) return 'i-lucide-file-image'
	if (mimeType.startsWith('video/')) return 'i-lucide-file-video'
	if (mimeType.startsWith('audio/')) return 'i-lucide-file-audio'
	const document = documentType(mimeType)
	if (document) return documentIcons[document]
	if (archives.test(baseType(mimeType))) return 'i-lucide-file-archive'
	if (isText(mimeType) || mimeType === 'application/pdf') return 'i-lucide-file-text'
	return 'i-lucide-file'
}

export const isText = (mimeType: string) =>
	mimeType.startsWith('text/') || /^application\/(json|xml)(;|$)/.test(mimeType)

export type PreviewKind = 'image' | 'video' | 'audio' | 'pdf' | 'text' | 'document' | 'none'

export function previewKind(mimeType: string): PreviewKind {
	if (/^image\/(png|jpeg|gif|webp|avif)$/.test(mimeType)) return 'image'
	if (/^video\/(mp4|webm)$/.test(mimeType)) return 'video'
	if (/^audio\/(mpeg|ogg|wav|flac|mp4|aac)$/.test(mimeType)) return 'audio'
	if (mimeType === 'application/pdf') return 'pdf'
	if (readableDocuments.has(baseType(mimeType))) return 'document'
	if (isText(mimeType)) return 'text'
	return 'none'
}

const snippets = new Map<string, Promise<string | null>>()

/** A decoder for the charset in a detected type such as `text/plain; charset=utf-16le`, UTF-8 when it has none. */
export function textDecoder(mimeType?: string) {
	const charset = /;\s*charset=([\w-]+)/i.exec(mimeType ?? '')?.[1]
	try {
		return new TextDecoder(charset ?? 'utf-8')
	}
	catch {
		return new TextDecoder()
	}
}

/** The first bytes of a text file, decoded leniently in its charset. Cached per file for the session. */
export function textSnippet(id: string, url: string, bytes = 2048, mimeType?: string): Promise<string | null> {
	const key = `${id}:${bytes}`
	let pending = snippets.get(key)
	if (!pending) {
		pending = fetch(url, { headers: { Range: `bytes=0-${bytes - 1}` }, credentials: 'same-origin' })
			.then(async r => r.ok ? textDecoder(mimeType).decode(await r.arrayBuffer()).replace(/\uFFFD$/, '') : null)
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
