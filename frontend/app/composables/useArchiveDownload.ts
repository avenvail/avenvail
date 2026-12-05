import * as Api from '~/api/generated'

/** Starts a browser download of an address, so the file streams to disk instead of into the page. */
export function startDownload(url: string) {
	const link = document.createElement('a')
	link.href = url
	link.download = ''
	link.rel = 'noopener'
	document.body.append(link)
	link.click()
	link.remove()
}

/** Downloads files as they are, or several files and folders as one ZIP the server streams. */
export function useArchiveDownload() {
	const notifyError = useErrorToast()
	const { t } = useI18n()
	const busy = ref(false)

	async function download(selection: { fileIds?: string[], folderIds?: string[] }) {
		const fileIds = selection.fileIds ?? []
		const folderIds = selection.folderIds ?? []
		if (fileIds.length === 1 && !folderIds.length) {
			startDownload(`/api/v1/files/${encodeURIComponent(fileIds[0]!)}/content?download=1`)
			return
		}
		if (!fileIds.length && !folderIds.length) return
		busy.value = true
		try {
			const { data } = await Api.createArchive({ body: { fileIds, folderIds } })
			startDownload(data.url)
		}
		catch (e) {
			notifyError(t('archive.error'), e)
		}
		finally {
			busy.value = false
		}
	}

	return { busy: readonly(busy), download }
}
