import * as Api from '~/api/generated'

interface FileListOptions {
	query: () => FileListQuery
	sort: () => string
	/** Whether the user is looking at the top of the list, where live additions may slot in. */
	atTop: () => boolean
	/** Called when a re-check takes a loaded file out of the view. */
	onLeave?: (id: string) => void
}

const lookupLimit = 200

/** The loaded files for the current view: the only owner of the list, its pagination and its request state. */
export function useFileList(o: FileListOptions) {
	const notifyError = useErrorToast()
	const { t } = useI18n()

	const files = ref<FileItem[]>([])
	const nextCursor = ref<string | null>(null)
	const total = ref<number | null>(null)
	const loading = ref(false)
	const loadingMore = ref(false)
	const error = ref<unknown>(null)
	let generation = 0
	let controller: AbortController | undefined
	let moreController: AbortController | undefined

	async function load() {
		const seq = ++generation
		live.reset()
		controller?.abort()
		moreController?.abort()
		loadingMore.value = false
		controller = new AbortController()
		loading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: o.query(), signal: controller.signal })
			if (seq !== generation) return
			files.value = page.items
			nextCursor.value = page.nextCursor
			total.value = page.total ?? null
			error.value = null
		}
		catch (e) {
			if (seq === generation) error.value = e
		}
		finally {
			if (seq === generation) loading.value = false
		}
	}

	async function loadMore() {
		if (!nextCursor.value || loadingMore.value) return
		const seq = generation
		const signal = (moreController = new AbortController()).signal
		loadingMore.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { ...o.query(), cursor: nextCursor.value }, signal })
			if (seq !== generation) return
			const seen = new Set(files.value.map(f => f.id))
			files.value.push(...page.items.filter(f => !seen.has(f.id)))
			nextCursor.value = page.nextCursor
		}
		catch (e) {
			if (seq === generation) notifyError(t('files.loadMoreError'), e)
		}
		finally {
			if (seq === generation) loadingMore.value = false
		}
	}

	/** Which of these files match the current view, loaded or not. */
	async function lookup(ids: string[], signal?: AbortSignal) {
		const found = new Map<string, FileItem>()
		for (let i = 0; i < ids.length; i += lookupLimit) {
			const { data: page } = await Api.listFiles({ query: { ...o.query(), id: ids.slice(i, i + lookupLimit), limit: lookupLimit }, signal })
			for (const f of page.items) found.set(f.id, f)
		}
		return found
	}

	async function reconcile(id: string) {
		const seq = generation
		try {
			const fresh = (await lookup([id])).get(id)
			if (seq !== generation) return
			const index = files.value.findIndex(f => f.id === id)
			if (index < 0) return
			if (fresh) {
				files.value[index] = fresh
			}
			else {
				files.value.splice(index, 1)
				if (total.value) total.value--
				o.onLeave?.(id)
			}
		}
		catch { /* the next full load corrects the list */ }
	}

	/** Applies an edit made in the inspector, then re-checks the file against the view. */
	function patch(detail: FileDetail) {
		const item = files.value.find(f => f.id === detail.id)
		if (!item) return
		item.name = detail.name
		item.revision = detail.revision
		item.folderId = detail.folderId
		item.tags = detail.tags
		item.shareUrl = detail.shares.find(s => s.active)?.url ?? null
		item.thumbnailUrl = detail.thumbnailUrl
		item.width = detail.width
		item.height = detail.height
		item.takenAt = detail.takenAt
		reconcile(detail.id)
	}

	function remove(id: string) {
		if (files.value.some(f => f.id === id) && total.value) total.value--
		files.value = files.value.filter(f => f.id !== id)
	}

	const live = useLiveFileList({
		items: () => files.value,
		apply: (next, nextTotal) => {
			files.value = next
			if (nextTotal !== null) total.value = nextTotal
		},
		lookup,
		query: o.query,
		sort: o.sort,
		generation: () => generation,
		hasMore: () => !!nextCursor.value,
		reload: load,
		atTop: o.atTop,
		leave: ids => ids.forEach(id => o.onLeave?.(id)),
	})

	return {
		files: computed(() => files.value),
		total: computed(() => total.value),
		nextCursor: computed(() => nextCursor.value),
		loading: computed(() => loading.value),
		loadingMore: computed(() => loadingMore.value),
		error: computed(() => error.value),
		generation: () => generation,
		load,
		loadMore,
		lookup,
		reconcile,
		patch,
		remove,
		incoming: live.incoming,
		showIncoming: live.showIncoming,
	}
}
