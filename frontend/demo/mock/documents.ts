import type * as Api from '~/api/generated'
import type { DemoFile } from './store'
import { email } from './contentTypes'
import { loadPdfjs, pdfAssets } from '~/utils/pdf'

export const documentTextName = 'Document text'
export const docx = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
const maxPages = 50
export const maxTextBytes = 1024 * 1024

/** The types the demo reads text from, like the server's Document text processor does for these. */
export function readsText(mimeType: string) {
	return mimeType === 'application/pdf' || mimeType === docx || mimeType === email || mimeType.split(';')[0]!.trim() === 'text/plain'
}

export function processingItem(processor: string, name: string, at: string, failed = false): Api.ProcessingItem {
	return { processor, name, state: failed ? 'failed' : 'succeeded', error: failed ? 'The file could not be read.' : null, updatedAt: at, skipReason: null, errorKind: failed ? 'permanent' : null }
}

/** The text the demo knows a file holds: its Document text attachment, or text from the seed. */
export function textOf(file: DemoFile): string | null {
	const attachment = file.detail.attachments.find(a => a.name === documentTextName)
	return (attachment && file.attachmentTexts[attachment.id]?.text) ?? file.text
}

/** Stores text as the file's "Document text" attachment, as the server's processor does, so search, previews and grid cards find it. The attachment becomes the only copy kept in session storage. */
export function attachDocumentText(file: DemoFile, id: string, text: string, at: string) {
	const trimmed = boundedText(text).trim()
	file.text = null
	file.detail.attachments = file.detail.attachments.filter(a => a.name !== documentTextName)
	file.detail.processing = [...file.detail.processing.filter(p => p.processor !== 'avenvail.documents.text'), processingItem('avenvail.documents.text', 'Document text', at)]
	if (!trimmed) return
	file.detail.attachments.push({
		id,
		name: documentTextName,
		kind: 'text',
		size: new Blob([trimmed]).size,
		contentUrl: `/api/v1/files/${file.detail.id}/attachments/${id}/content`,
		createdAt: at,
		provenance: { source: 'processor', tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at },
	})
	file.attachmentTexts[id] = { text: trimmed, from: null }
}

/** Reads the text layer of a PDF with pdf.js; null when it can't be read. Scanned pages have none. */
export async function pdfText(pdf: Blob): Promise<string | null> {
	try {
		const pdfjs = await loadPdfjs()
		const task = pdfjs.getDocument({ data: new Uint8Array(await pdf.arrayBuffer()), ...pdfAssets, enableXfa: false })
		try {
			const doc = await task.promise
			const pages: string[] = []
			for (let n = 1; n <= Math.min(doc.numPages, maxPages); n++) {
				const content = await (await doc.getPage(n)).getTextContent()
				pages.push(content.items.map(item => 'str' in item ? item.str + (item.hasEOL ? '\n' : '') : '').join(''))
			}
			return pages.join('\n\n')
		}
		finally {
			void task.destroy()
		}
	}
	catch {
		return null
	}
}

/** Reads a Word document's text with Mammoth, which the preview already uses. */
export async function docxText(blob: Blob): Promise<string | null> {
	try {
		const { default: mammoth } = await import('mammoth')
		return (await mammoth.extractRawText({ arrayBuffer: await blob.arrayBuffer() })).value
	}
	catch {
		return null
	}
}

/** Text kept for a file, cut to the server's 1 MiB limit at a character boundary. */
export function boundedText(text: string) {
	const bytes = new TextEncoder().encode(text)
	if (bytes.length <= maxTextBytes) return text
	return new TextDecoder().decode(bytes.slice(0, maxTextBytes)).replace(/�$/, '')
}
