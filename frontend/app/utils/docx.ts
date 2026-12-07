import type { DOMPurify } from 'dompurify'

/** Word documents larger than this open as their text, so a huge file doesn't stall the browser. */
export const maxWordPreviewBytes = 25 * 1024 * 1024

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

/** A .docx file as sanitized HTML: headings, lists, tables, links and images, without page layout. Loads the converter the first time. */
export async function wordToHtml(data: ArrayBuffer): Promise<string> {
	const [{ default: mammoth }, { default: purify }] = await Promise.all([import('mammoth'), import('dompurify')])
	const { value } = await mammoth.convertToHtml({ arrayBuffer: data }, { idPrefix: 'document-preview-' })
	return sanitizeDocumentHtml(purify, value)
}
