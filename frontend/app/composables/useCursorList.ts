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
	let refreshController: AbortController | undefined
	let refreshes = 0
	let pages = 0

	async function load() {
		const seq = ++generation
		controller?.abort()
		refreshController?.abort()
		moreController?.abort()
		loadingMore.value = false
		controller = new AbortController()
		loading.value = true
		try {
			const page = await o.fetch(undefined, controller.signal)
			if (seq !== generation) return
			items.value = page.items
			pages = 1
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

	/**
	 * Reloads as many pages as were loaded, after a change the user made. Unlike refresh it always runs: it cancels
	 * pending loads and next pages, and a failure keeps the list and shows an error.
	 */
	async function reload() {
		const seq = ++generation
		controller?.abort()
		refreshController?.abort()
		moreController?.abort()
		loadingMore.value = false
		const signal = (controller = new AbortController()).signal
		const wanted = Math.max(pages, 1)
		loading.value = true
		try {
			const fresh: P[] = []
			let cursor: string | undefined
			do {
				const page = await o.fetch(cursor, signal)
				if (seq !== generation) return
				fresh.push(page)
				cursor = page.nextCursor ?? undefined
			} while (cursor && fresh.length < wanted)
			const byKey = new Map<string, T>()
			for (const item of fresh.flatMap(p => p.items)) {
				if (!byKey.has(o.key(item))) byKey.set(o.key(item), item)
			}
			items.value = [...byKey.values()]
			pages = fresh.length
			nextCursor.value = fresh.at(-1)!.nextCursor ?? null
			error.value = null
			fresh.forEach(p => o.onPage?.(p))
		}
		catch (e) {
			if (seq === generation) notifyError(o.loadMoreError(), e)
		}
		finally {
			if (seq === generation) loading.value = false
		}
	}

	/** Does nothing while a load is pending, since the cursor still belongs to the previous query. */
	async function loadMore() {
		if (!nextCursor.value || loadingMore.value || loading.value) return
		const seq = generation
		refreshes++
		refreshController?.abort()
		const signal = (moreController = new AbortController()).signal
		loadingMore.value = true
		try {
			const page = await o.fetch(nextCursor.value, signal)
			if (seq !== generation) return
			const seen = new Set(items.value.map(o.key))
			items.value.push(...page.items.filter(i => !seen.has(o.key(i))))
			pages++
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

	/** Reloads every page loaded so far. A newer refresh, load or next page wins over an older refresh. */
	async function refresh() {
		if (loading.value || loadingMore.value) return
		const seq = generation
		const mine = ++refreshes
		refreshController?.abort()
		const controller = (refreshController = new AbortController())
		try {
			const fresh: P[] = []
			let cursor: string | undefined
			do {
				const page = await o.fetch(cursor, controller.signal)
				if (seq !== generation || mine !== refreshes) return
				fresh.push(page)
				cursor = page.nextCursor ?? undefined
			} while (cursor && fresh.length < pages)
			const byKey = new Map<string, T>()
			for (const item of fresh.flatMap(p => p.items)) {
				if (!byKey.has(o.key(item))) byKey.set(o.key(item), item)
			}
			items.value = [...byKey.values()]
			nextCursor.value = fresh.at(-1)!.nextCursor ?? null
			error.value = null
			fresh.forEach(p => o.onPage?.(p))
		}
		catch {
			// Background refresh: the list stays as it was until the next change or poll.
		}
	}

	onScopeDispose(() => {
		controller?.abort()
		refreshController?.abort()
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
		refresh,
		reload,
	}
}
