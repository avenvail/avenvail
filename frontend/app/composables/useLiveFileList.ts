import * as Api from '~/api/generated'

/** The list a live refresh updates, owned by useFileList. */
export interface LiveListTarget {
	items: () => FileItem[]
	/** Replaces the loaded files; a null total keeps the current one. */
	apply: (files: FileItem[], total: number | null) => void
	lookup: (ids: string[], signal: AbortSignal) => Promise<Map<string, FileItem>>
	query: () => FileListQuery
	sort: () => string
	/** Changes whenever the list is reloaded for a new view. */
	generation: () => number
	hasMore: () => boolean
	reload: () => Promise<void>
	atTop: () => boolean
}

const lookupLimit = 200
const resyncLimit = 1000
const headSize = 50

/**
 * Keeps the loaded page of files current from live hints. The API decides membership: changed ids are looked up with
 * the current filters, files that stop matching leave, and files new to the view either slot into a newest-first
 * list whose top the user is looking at, or wait behind a "new files" notice.
 */
export function useLiveFileList(o: LiveListTarget) {
	const { on, onResync } = useLiveEvents()
	const pending = new IdBatch()
	const incoming = ref<string[]>([])

	let retry: ReturnType<typeof setTimeout> | undefined
	let retryDelay = 5000
	const refresher = new Refresher(async (signal) => {
		try {
			await refresh(signal)
			retryDelay = 5000
		}
		catch (e) {
			if (signal.aborted) return
			pending.markAll()
			clearTimeout(retry)
			retry = setTimeout(() => refresher.request(), retryDelay)
			retryDelay = Math.min(retryDelay * 2, 60_000)
			throw e
		}
	}, 150)

	async function refresh(signal: AbortSignal) {
		const generation = o.generation()
		const { all, ids } = pending.take(lookupLimit)
		const loaded = new Set(o.items().map(f => f.id))
		if (all && loaded.size > resyncLimit) {
			await o.reload()
			return
		}
		const targets = all ? [...loaded] : ids
		const found = await o.lookup(targets, signal)
		const { data: head } = await Api.listFiles({ query: { ...o.query(), limit: headSize }, signal })
		if (signal.aborted || generation !== o.generation()) return

		const removed = new Set(targets.filter(id => loaded.has(id) && !found.has(id)))
		const next = o.items().filter(f => !removed.has(f.id)).map(f => found.get(f.id) ?? f)
		const present = new Set(next.map(f => f.id))
		const candidates = new Map<string, FileItem>()
		for (const f of [...found.values(), ...head.items]) {
			if (!present.has(f.id)) candidates.set(f.id, f)
		}
		const shown: FileItem[] = []
		const waiting: string[] = []
		const newest = o.sort() === 'newest'
		const atTop = o.atTop()
		for (const f of candidates.values()) {
			const beyond = o.hasMore() && next.length > 0 && f.createdAt < next[next.length - 1]!.createdAt
			if (newest && beyond) continue
			if (newest && atTop) shown.push(f)
			else waiting.push(f.id)
		}
		o.apply(shown.length ? [...shown, ...next].sort((a, b) => b.createdAt.localeCompare(a.createdAt)) : next, head.total ?? null)
		incoming.value = [...new Set([...incoming.value.filter(id => !removed.has(id) && !shown.some(f => f.id === id)), ...waiting])]
	}

	function changed(change: LiveChange) {
		pending.add(change.fileIds)
		refresher.request()
	}

	function resync() {
		pending.markAll()
		refresher.request()
	}

	on('files.changed', changed)
	on('files.removed', changed)
	on('runs.changed', changed)
	onResync(resync)
	useFallbackPoll(resync, 30_000)

	/** The view changed: drop work for the old one. */
	function reset() {
		clearTimeout(retry)
		refresher.cancel()
		pending.take(Infinity)
		incoming.value = []
	}

	async function showIncoming() {
		incoming.value = []
		await o.reload()
	}

	onScopeDispose(() => {
		clearTimeout(retry)
		refresher.cancel()
	})

	return { incoming, reset, showIncoming }
}

/** Refreshes shared lists (folders, tags, fields) that a page has loaded, when the stream says they changed. */
export function useLiveSharedState() {
	const { on, onResync } = useLiveEvents()
	const folders = useFolders()
	const tags = useTags()
	const fields = useFields()
	const refreshFolders = new Refresher(() => folders.refresh(), 300)
	const refreshTags = new Refresher(() => tags.refresh(), 300)
	const refreshFields = new Refresher(() => fields.refresh(), 300)
	const quarantine = useQuarantineCount()
	const refreshQuarantine = new Refresher(() => quarantine.refresh(), 300)
	const moves = new Set(['created', 'imported', 'moved', 'restored'])

	function foldersStale() {
		if (folders.loaded.value) refreshFolders.request()
	}

	on('folders.changed', foldersStale)
	on('files.removed', foldersStale)
	on('files.changed', (change) => {
		if (change.reasons?.some(r => moves.has(r))) foldersStale()
		if (change.reasons?.includes('tagged') && tags.loaded.value) refreshTags.request()
	})
	on('tags.changed', () => { if (tags.loaded.value) refreshTags.request() })
	on('fields.changed', () => { if (fields.loaded.value) refreshFields.request() })
	on('quarantine.changed', () => { if (quarantine.count.value !== null) refreshQuarantine.request() })
	onResync(() => {
		foldersStale()
		if (tags.loaded.value) refreshTags.request()
		if (fields.loaded.value) refreshFields.request()
		if (quarantine.count.value !== null) refreshQuarantine.request()
	})
}
