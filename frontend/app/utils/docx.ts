import type { DOMPurify } from 'dompurify'

/** Word documents larger than this open as their text, so a huge file doesn't stall the browser. */
export const maxWordPreviewBytes = 25 * 1024 * 1024
/** The same, for the size of everything inside the document once unzipped. */
export const maxWordUnpackedBytes = 100 * 1024 * 1024
export const wordConvertTimeoutMs = 20_000

const allowedUris = /^(?:https?:|mailto:|#|data:image\/(?:png|jpeg|gif|webp|bmp);base64,)/i

/** Document HTML made safe to show in the dashboard: no scripts, styles, forms or frames, links open in a new tab. */
export function sanitizeDocumentHtml(purify: DOMPurify, html: string): string {
	purify.addHook('afterSanitizeAttributes', (node) => {
		if (node.tagName !== 'A') return
		const href = node.getAttribute('href') ?? ''
		if (href.startsWith('#')) return
		node.setAttribute('target', '_blank')
		node.setAttribute('rel', 'noopener noreferrer nofollow')
	})
	try {
		return purify.sanitize(html, {
			USE_PROFILES: { html: true },
			FORBID_TAGS: ['style', 'form', 'input', 'button', 'select', 'textarea', 'iframe', 'object', 'embed', 'svg', 'math'],
			FORBID_ATTR: ['style', 'class'],
			ALLOWED_URI_REGEXP: allowedUris,
		})
	}
	finally {
		purify.removeHook('afterSanitizeAttributes')
	}
}

const endOfDirectory = 0x06054B50
const directoryEntry = 0x02014B50

/** What a zip file says its entries add up to once unpacked, from its central directory. Null when it isn't a plain zip (or is ZIP64). */
export function unpackedSize(data: ArrayBuffer): number | null {
	const view = new DataView(data)
	let end = -1
	for (let i = data.byteLength - 22; i >= Math.max(0, data.byteLength - 22 - 0xFFFF); i--) {
		if (view.getUint32(i, true) === endOfDirectory) {
			end = i
			break
		}
	}
	if (end < 0) return null
	const count = view.getUint16(end + 10, true)
	let at = view.getUint32(end + 16, true)
	if (count === 0xFFFF || at === 0xFFFFFFFF) return null
	let total = 0
	for (let n = 0; n < count; n++) {
		if (at + 46 > data.byteLength || view.getUint32(at, true) !== directoryEntry) return null
		const size = view.getUint32(at + 24, true)
		if (size === 0xFFFFFFFF) return null
		total += size
		at += 46 + view.getUint16(at + 28, true) + view.getUint16(at + 30, true) + view.getUint16(at + 32, true)
	}
	return total
}

export type WordConversion = { html: string } | { error: string }

/** Runs the converter in a worker, so a slow document can't freeze the page; stops it on timeout or abort. */
function convertInWorker(data: ArrayBuffer, signal?: AbortSignal): Promise<string> {
	return new Promise((resolve, reject) => {
		if (signal?.aborted) {
			reject(new Error('aborted'))
			return
		}
		const worker = new Worker(new URL('../workers/docx.worker.ts', import.meta.url), { type: 'module' })
		const stop = (error?: Error, html?: string) => {
			clearTimeout(timer)
			signal?.removeEventListener('abort', onAbort)
			worker.terminate()
			if (error) reject(error)
			else resolve(html!)
		}
		const onAbort = () => stop(new Error('aborted'))
		const timer = setTimeout(() => stop(new Error('timed out')), wordConvertTimeoutMs)
		signal?.addEventListener('abort', onAbort)
		worker.onmessage = (e: MessageEvent<WordConversion>) => 'html' in e.data ? stop(undefined, e.data.html) : stop(new Error(e.data.error))
		worker.onerror = (e) => {
			e.preventDefault()
			stop(new Error(e.message || 'worker failed'))
		}
		worker.postMessage(data, [data])
	})
}

/** A .docx file as sanitized HTML: headings, lists, tables, links and images, without page layout. Throws when it's too big, too slow or broken. */
export async function wordToHtml(data: ArrayBuffer, signal?: AbortSignal): Promise<string> {
	if (signal?.aborted) throw new Error('aborted')
	const size = unpackedSize(data)
	if (size === null || size > maxWordUnpackedBytes) throw new Error('too large')
	const [html, { default: purify }] = await Promise.all([convertInWorker(data, signal), import('dompurify')])
	return sanitizeDocumentHtml(purify, html)
}
