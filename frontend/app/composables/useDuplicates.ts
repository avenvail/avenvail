import * as Api from '~/api/generated'

/** Groups of identical files, sorted and shown as chosen, and trashing copies of a group. */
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

	/** Reads the group again; it leaves the list once fewer than two copies are left. */
	async function refreshGroup(before: Api.DuplicateGroup) {
		let after: Api.DuplicateGroup | null = null
		try {
			after = (await Api.getDuplicateGroup({ path: { sha256: before.sha256 } })).data
		}
		catch (e) {
			if ((e as { statusCode?: number }).statusCode !== 404) {
				await list.reload()
				return list.items.value.find(g => g.sha256 === before.sha256) ?? null
			}
		}
		const index = list.items.value.findIndex(g => g.sha256 === before.sha256)
		if (index >= 0) {
			if (after) list.items.value.splice(index, 1, after)
			else list.items.value.splice(index, 1)
		}
		totals.value = adjustTotals(totals.value, before, after)
		return after
	}

	/** Trashes the given copies and returns the group as it is afterwards, or null once it has no other copies. */
	async function trash(group: Api.DuplicateGroup, ids: string[]): Promise<Api.DuplicateGroup | null> {
		if (!ids.length) return group
		busy.value = group.sha256
		try {
			const { data: result } = await Api.bulkFiles({ body: { action: 'trash', ids } })
			bulkToast(
				toast, t, result,
				t(result.trashed === false ? 'duplicates.deleted' : 'duplicates.trashed', { n: result.succeeded }, result.succeeded),
				result.trashed === false ? '' : t('duplicates.trashedHelp'),
			)
			return await refreshGroup(group)
		}
		catch (e) {
			notifyError(t('duplicates.trashError'), e)
			return group
		}
		finally {
			busy.value = null
		}
	}

	/** Trashes every listed copy but the one to keep. */
	function keepOnly(group: Api.DuplicateGroup, keepId: string) {
		return trash(group, group.files.filter(f => f.id !== keepId).map(f => f.id))
	}

	return { ...list, totals, sort, view, busy, trash, keepOnly }
}
