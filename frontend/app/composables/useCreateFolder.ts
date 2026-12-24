/** Creates a folder typed into a folder picker, such as `Bills` or `Bills / 2026`, and passes on its id, unless the picker closed or `cancel` ran first. */
export function useCreateFolder(select: (id: string) => void) {
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const { createPath } = useFolders()
	const creating = ref(false)
	let current = 0

	function cancel() {
		current++
		creating.value = false
	}
	onScopeDispose(cancel)

	async function createFolder(text: string) {
		if (creating.value) return
		creating.value = true
		const request = ++current
		try {
			const folder = await createPath(text)
			if (folder && request === current) select(folder.id)
		}
		catch (e) {
			notifyError(t('folders.createError'), e)
		}
		finally {
			if (request === current) creating.value = false
		}
	}

	return { creating, createFolder, cancel }
}
