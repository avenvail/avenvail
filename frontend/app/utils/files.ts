/** The files page with the file selected in its folder. */
export function fileLocation(file: { id: string, folderId?: string | null }) {
	return { path: '/', query: { ...(file.folderId ? { folder: file.folderId } : {}), file: file.id } }
}
