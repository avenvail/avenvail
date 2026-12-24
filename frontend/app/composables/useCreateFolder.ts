/** Creates a folder typed into a folder picker, such as `Bills` or `Bills / 2026`, and passes on its id. */
export function useCreateFolder(select: (id: string) => void) {
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const { createPath } = useFolders()
	const creating = ref(false)

	async function createFolder(text: string) {
		if (creating.value) return
		creating.value = true
		try {
			const folder = await createPath(text)
			if (folder) select(folder.id)
		}
		catch (e) {
			notifyError(t('folders.createError'), e)
		}
		finally {
			creating.value = false
		}
	}

	return { creating, createFolder }
}
