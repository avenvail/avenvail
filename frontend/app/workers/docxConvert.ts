import mammoth from 'mammoth'

/** Mammoth's HTML for a .docx, not yet sanitized. Runs in the docx worker. */
export async function docxToHtml(data: ArrayBuffer): Promise<string> {
	const { value } = await mammoth.convertToHtml({ arrayBuffer: data }, { idPrefix: 'document-preview-' })
	return value
}
