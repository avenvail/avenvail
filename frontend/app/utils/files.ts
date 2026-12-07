/** The files page with the file selected in its folder. */
export function fileLocation(file: { id: string, folderId?: string | null }) {
	return { path: '/', query: { ...(file.folderId ? { folder: file.folderId } : {}), file: file.id } }
}

export const documentTextProcessor = 'avenvail.documents.text'

/** Whether processor runs are reading a document's text, rather than making a preview. */
export function processingKind(runs: { processor?: string }[]): 'text' | 'preview' {
	return runs.length > 0 && runs.every(r => r.processor === documentTextProcessor) ? 'text' : 'preview'
}
