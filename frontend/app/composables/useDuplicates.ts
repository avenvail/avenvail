import * as Api from '~/api/generated'

/** Groups of identical files, and trashing the extra copies of a group while keeping its oldest file. */
export function useDuplicates() {
	const { t } = useI18n()
	const toast = useToast()
	const notifyError = useErrorToast()
	const total = ref(0)
	const totalWasted = ref(0)

	const list = useCursorList<Api.DuplicateGroup, Api.DuplicatePage>({
		fetch: async (cursor, signal) => (await Api.listDuplicates({ query: { cursor }, signal })).data,
		key: g => g.sha256,
		onPage: (page) => {
			if (page.total !== null) total.value = page.total
			if (page.totalWasted !== null) totalWasted.value = page.totalWasted
		},
		loadMoreError: () => t('duplicates.loadError'),
	})

	const busy = ref<string | null>(null)

	/** Trashes the given files, or every listed file of the group but the oldest. */
	async function trash(group: Api.DuplicateGroup, ids = group.files.slice(1).map(f => f.id)) {
		if (!ids.length) return
		busy.value = group.sha256
		try {
			const { data: result } = await Api.bulkFiles({ body: { action: 'trash', ids } })
			bulkToast(
				toast, t, result,
				t(result.trashed === false ? 'duplicates.deleted' : 'duplicates.trashed', { n: result.succeeded }, result.succeeded),
				result.trashed === false ? '' : t('duplicates.trashedHelp'),
			)
			await list.load()
		}
		catch (e) {
			notifyError(t('duplicates.trashError'), e)
		}
		finally {
			busy.value = null
		}
	}

	return { ...list, total, totalWasted, busy, trash }
}
