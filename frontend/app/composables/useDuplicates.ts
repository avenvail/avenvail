import * as Api from '~/api/generated'

/** Groups of identical files, sorted and shown as chosen, and cleaning up copies of a group. */
export function useDuplicates() {
	const { t } = useI18n()
	const toast = useToast()
	const notifyError = useErrorToast()
	const totals = ref<DuplicateTotals>({ groups: 0, extra: 0, wasted: 0 })

	const storedSort = readStored('avenvail.duplicates.sort') as DuplicateSort | null
	const sort = ref<DuplicateSort>(storedSort && duplicateSorts.includes(storedSort) ? storedSort : 'wasted')
	const view = ref<'grid' | 'list'>(readStored('avenvail.duplicates.view') === 'list' ? 'list' : 'grid')
	watch(view, v => writeStored('avenvail.duplicates.view', v))

	const list = useCursorList<Api.DuplicateGroup, Api.DuplicatePage>({
		fetch: async (cursor, signal) => (await Api.listDuplicates({ query: { cursor, sort: sort.value }, signal })).data,
		key: g => g.sha256,
		onPage: (page) => {
			if (page.total !== null && page.total !== undefined) {
				totals.value = { groups: page.total, extra: page.totalExtra ?? 0, wasted: page.totalWasted ?? 0 }
			}
		},
		loadMoreError: () => t('duplicates.loadError'),
	})

	watch(sort, (v) => {
		writeStored('avenvail.duplicates.sort', v)
		list.load()
	})

	const busy = ref<string | null>(null)

	/** Every copy of the group, or null once fewer than two are left. */
	async function readGroup(sha256: string): Promise<Api.DuplicateGroup | null> {
		try {
			return (await Api.getDuplicateGroup({ path: { sha256 } })).data
		}
		catch (e) {
			if ((e as { statusCode?: number }).statusCode === 404) return null
			throw e
		}
	}

	/**
	 * Trashes the given copies; with `keep`, they must be every other copy. `group` must be the one read with readGroup,
	 * since the server refuses when the copies or their links and metadata changed since. Returns the group as it is afterwards,
	 * or null once it has no other copies. The loaded pages are read again, so order, totals and cursor agree.
	 */
	async function cleanUp(group: Api.DuplicateGroup, trash: string[], keep?: string): Promise<Api.DuplicateGroup | null> {
		if (!trash.length) return group
		busy.value = group.sha256
		try {
			const { data: result } = await Api.cleanUpDuplicates({ path: { sha256: group.sha256 }, body: { keep: keep ?? null, trash, review: group.review } })
			toast.add({
				title: t(result.deleted ? 'duplicates.deleted' : 'duplicates.trashed', { n: result.trashed }, result.trashed),
				description: result.deleted ? undefined : t('duplicates.trashedHelp'),
				color: 'success',
				icon: 'i-lucide-check',
			})
			await list.reload()
			return result.group ?? null
		}
		catch (e) {
			notifyError(t('duplicates.trashError'), e)
			if ((e as { statusCode?: number }).statusCode !== 409) return group
			await list.reload()
			try {
				return await readGroup(group.sha256)
			}
			catch {
				return group
			}
		}
		finally {
			busy.value = null
		}
	}

	return { ...list, totals, sort, view, busy, readGroup, cleanUp }
}
