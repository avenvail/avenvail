/** The files page with the file selected in its folder. */
export function fileLocation(file: { id: string, folderId?: string | null }) {
	return { path: '/', query: { ...(file.folderId ? { folder: file.folderId } : {}), file: file.id } }
}

/** A files page link that also opens the file's full-screen preview. */
export function withPreview(to: ReturnType<typeof fileLocation>, id: string) {
	return { ...to, query: { ...to.query, preview: id } }
}

export const documentTextProcessor = 'avenvail.documents.text'

/** Whether processor runs are reading a document's text, rather than making a preview. */
export function processingKind(runs: { processor?: string }[]): 'text' | 'preview' {
	return runs.length > 0 && runs.every(r => r.processor === documentTextProcessor) ? 'text' : 'preview'
}

const documentTextName = 'document text'

/** Where the text read from a document is: a list item says, a full file has it among its attachments. */
export function documentTextUrl(file: { textUrl?: string | null, attachments?: { name: string, contentUrl: string }[] }): string | null {
	if (file.textUrl !== undefined) return file.textUrl
	return file.attachments?.find(a => a.name.toLowerCase() === documentTextName)?.contentUrl ?? null
}
