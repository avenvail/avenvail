interface CursorPage<T> {
	items: T[]
	nextCursor?: string | null
}

interface CursorListOptions<T, P extends CursorPage<T>> {
	fetch: (cursor: string | undefined, signal: AbortSignal) => Promise<P>
	key: (item: T) => string
	/** Called with every page that is kept, first or next. */
	onPage?: (page: P) => void
	/** The toast title when a next page fails to load. */
	loadMoreError: () => string
}

/** A list read page by page with a cursor. A newer load wins over an older one and cancels its next page. */
export function useCursorList<T, P extends CursorPage<T>>(o: CursorListOptions<T, P>) {
	const notifyError = useErrorToast()

	const items = ref<T[]>([]) as Ref<T[]>
	const nextCursor = ref<string | null>(null)
	const loading = ref(false)
	const loadingMore = ref(false)
	const error = ref<unknown>(null)
	let generation = 0
	let controller: AbortController | undefined
	let moreController: AbortController | undefined

	async function load() {
		const seq = ++generation
		controller?.abort()
		moreController?.abort()
		loadingMore.value = false
		controller = new AbortController()
		loading.value = true
		try {
			const page = await o.fetch(undefined, controller.signal)
			if (seq !== generation) return
			items.value = page.items
			nextCursor.value = page.nextCursor ?? null
			error.value = null
			o.onPage?.(page)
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
			const page = await o.fetch(nextCursor.value, signal)
			if (seq !== generation) return
			const seen = new Set(items.value.map(o.key))
			items.value.push(...page.items.filter(i => !seen.has(o.key(i))))
			nextCursor.value = page.nextCursor ?? null
			o.onPage?.(page)
		}
		catch (e) {
			if (seq === generation) notifyError(o.loadMoreError(), e)
		}
		finally {
			if (seq === generation) loadingMore.value = false
		}
	}

	onScopeDispose(() => {
		controller?.abort()
		moreController?.abort()
	})

	return {
		items,
		nextCursor: computed(() => nextCursor.value),
		loading: computed(() => loading.value),
		loadingMore: computed(() => loadingMore.value),
		error: computed(() => error.value),
		load,
		loadMore,
	}
}
