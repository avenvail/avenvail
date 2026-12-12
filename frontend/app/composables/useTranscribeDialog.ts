/** The Transcribe dialog, shared by the Files page's menus, the selection bar and file details. */
export function useTranscribeDialog() {
	const fileIds = useState<string[]>('transcribe-dialog-files', () => [])
	const open = computed({
		get: () => fileIds.value.length > 0,
		set: (value: boolean) => { if (!value) fileIds.value = [] },
	})

	function openFor(ids: string[]) {
		fileIds.value = [...ids]
	}

	return { fileIds, open, openFor }
}
