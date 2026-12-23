// Mirrors backend Files/ContentTypes.cs and Files/BlobServing.cs: the type comes from the bytes, never from the browser,
// and only passive types render inline.

export const octetStream = 'application/octet-stream'
export const plainText = 'text/plain; charset=utf-8'
export const email = 'message/rfc822'

const activeExtensions = new Set(['html', 'htm', 'xhtml', 'xht', 'shtml', 'svg', 'svgz', 'xml', 'xsl', 'xslt', 'mht', 'mhtml'])

const inlineAllowlist = new Set([
	'image/png', 'image/jpeg', 'image/gif', 'image/webp', 'image/avif',
	'video/mp4', 'video/webm', 'audio/mpeg', 'audio/ogg', 'audio/wav', 'audio/flac', 'audio/mp4',
	plainText,
])

export const sniffBytes = 4096

function extensionOf(name: string) {
	const dot = name.lastIndexOf('.')
	return dot > 0 ? name.slice(dot + 1).toLowerCase() : ''
}

function startsWith(prefix: Uint8Array, bytes: number[] | string, at = 0) {
	const values = typeof bytes === 'string' ? [...bytes].map(c => c.charCodeAt(0)) : bytes
	if (prefix.length < at + values.length) return false
	return values.every((b, i) => prefix[at + i] === b)
}

const isRiff = (prefix: Uint8Array, form: string) => startsWith(prefix, 'RIFF') && startsWith(prefix, form, 8)

function zipType(extension: string) {
	return ({
		docx: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
		xlsx: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
		pptx: 'application/vnd.openxmlformats-officedocument.presentationml.presentation',
		odt: 'application/vnd.oasis.opendocument.text',
		ods: 'application/vnd.oasis.opendocument.spreadsheet',
		odp: 'application/vnd.oasis.opendocument.presentation',
		epub: 'application/epub+zip',
	} as Record<string, string>)[extension] ?? 'application/zip'
}

function oleType(extension: string) {
	return ({ doc: 'application/msword', xls: 'application/vnd.ms-excel', ppt: 'application/vnd.ms-powerpoint' } as Record<string, string>)[extension] ?? octetStream
}

function looksLikeText(prefix: Uint8Array) {
	if (!prefix.length) return true
	if (prefix.includes(0)) return false
	const decoder = new TextDecoder('utf-8', { fatal: true })
	for (let trim = 0; trim <= Math.min(3, prefix.length - 1); trim++) {
		try {
			decoder.decode(prefix.subarray(0, prefix.length - trim))
			return true
		}
		catch {}
	}
	return false
}

export function detectType(prefix: Uint8Array, name: string): string {
	const extension = extensionOf(name)
	if (startsWith(prefix, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return 'image/png'
	if (startsWith(prefix, [0xFF, 0xD8, 0xFF])) return 'image/jpeg'
	if (startsWith(prefix, 'GIF87a') || startsWith(prefix, 'GIF89a')) return 'image/gif'
	if (isRiff(prefix, 'WEBP')) return 'image/webp'
	if (isRiff(prefix, 'WAVE')) return 'audio/wav'
	if (startsWith(prefix, '%PDF-')) return 'application/pdf'
	if (startsWith(prefix, 'OggS')) return 'audio/ogg'
	if (startsWith(prefix, 'fLaC')) return 'audio/flac'
	if (startsWith(prefix, 'ID3') || (prefix.length > 1 && prefix[0] === 0xFF && (prefix[1]! & 0xE0) === 0xE0)) return 'audio/mpeg'
	if (startsWith(prefix, [0x1A, 0x45, 0xDF, 0xA3])) return extension === 'webm' ? 'video/webm' : 'video/x-matroska'
	if (startsWith(prefix, 'ftyp', 4)) {
		if (startsWith(prefix, 'avif', 8) || startsWith(prefix, 'avis', 8)) return 'image/avif'
		if (startsWith(prefix, 'M4A ', 8)) return 'audio/mp4'
		if (startsWith(prefix, 'qt  ', 8)) return 'video/quicktime'
		if (prefix.length >= 12) return 'video/mp4'
	}
	if (startsWith(prefix, [0x50, 0x4B, 0x03, 0x04]) || startsWith(prefix, [0x50, 0x4B, 0x05, 0x06])) return zipType(extension)
	if (startsWith(prefix, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) return oleType(extension)
	if (startsWith(prefix, [0x1F, 0x8B])) return 'application/gzip'
	if (startsWith(prefix, [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C])) return 'application/x-7z-compressed'
	if (startsWith(prefix, [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07])) return 'application/vnd.rar'
	if (startsWith(prefix, [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00])) return 'application/x-xz'
	if (startsWith(prefix, [0x28, 0xB5, 0x2F, 0xFD])) return 'application/zstd'
	if (startsWith(prefix, 'BZh') && prefix.length >= 4 && prefix[3]! >= 0x31 && prefix[3]! <= 0x39) return 'application/x-bzip2'
	if (startsWith(prefix, 'ustar', 257)) return 'application/x-tar'
	if (startsWith(prefix, '{\\rtf')) return 'application/rtf'
	if (activeExtensions.has(extension)) {
		if (extension === 'svg' || extension === 'svgz') return 'image/svg+xml'
		if (extension === 'xml' || extension === 'xsl' || extension === 'xslt') return 'application/xml'
		return 'text/html'
	}
	if (!looksLikeText(prefix)) return octetStream
	return extension === 'eml' ? email : plainText
}

export function servingPolicy(type: string): { contentType: string, inline: boolean } {
	if (inlineAllowlist.has(type.toLowerCase())) return { contentType: type, inline: true }
	return { contentType: type === 'application/pdf' ? type : octetStream, inline: false }
}

export const isInlineImage = (type: string) => type.startsWith('image/') && inlineAllowlist.has(type)

export function servingHeaders(type: string, name: string, download: boolean): Record<string, string> {
	const policy = servingPolicy(type)
	const inline = policy.inline && !download
	return {
		'Content-Type': policy.contentType,
		'Content-Disposition': `${inline ? 'inline' : 'attachment'}; filename*=UTF-8''${encodeURIComponent(name)}`,
		'Content-Security-Policy': 'sandbox',
		'X-Content-Type-Options': 'nosniff',
		'Cross-Origin-Resource-Policy': 'same-origin',
		'Referrer-Policy': 'no-referrer',
		'Cache-Control': 'no-store',
	}
}
