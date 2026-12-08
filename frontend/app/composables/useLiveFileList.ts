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
	/** Called with files a refresh found no longer in the view. */
	leave?: (ids: string[]) => void
}

const lookupLimit = 200
const resyncLimit = 1000
const headSize = 50

/** SQLite's NOCASE: folds ASCII letters only, then compares by code point. */
function noCase(a: string, b: string) {
	const x = a.replace(/[A-Z]/g, c => c.toLowerCase())
	const y = b.replace(/[A-Z]/g, c => c.toLowerCase())
	return x < y ? -1 : x > y ? 1 : 0
}

function byId(a: FileItem, b: FileItem) {
	return a.id < b.id ? -1 : a.id > b.id ? 1 : 0
}

/** The server's order for a sort whose key can change after upload, or null when edits never move a file. */
export function fileOrder(sort: string): ((a: FileItem, b: FileItem) => number) | null {
	switch (sort) {
		case 'name-asc': return (a, b) => noCase(a.name, b.name) || byId(a, b)
		case 'name-desc': return (a, b) => noCase(b.name, a.name) || byId(b, a)
		case 'size-asc': return (a, b) => a.size - b.size || byId(a, b)
		case 'size-desc': return (a, b) => b.size - a.size || byId(b, a)
		default: return null
	}
}

/** Moves files whose sort key changed to their sorted place; one that now sorts past the loaded page leaves it. */
function reposition(files: FileItem[], moved: Set<string>, order: (a: FileItem, b: FileItem) => number, hasMore: boolean) {
	const list = files.filter(f => !moved.has(f.id))
	for (const f of files.filter(f => moved.has(f.id))) {
		const index = list.findIndex(other => order(f, other) < 0)
		if (index >= 0) list.splice(index, 0, f)
		else if (!hasMore) list.push(f)
	}
	return list
}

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
		const order = fileOrder(o.sort())
		const moved = new Set(order ? o.items().filter(f => found.has(f.id) && order(f, found.get(f.id)!) !== 0).map(f => f.id) : [])
		const kept = o.items().filter(f => !removed.has(f.id)).map(f => found.get(f.id) ?? f)
		const next = moved.size ? reposition(kept, moved, order!, o.hasMore()) : kept
		const present = new Set(next.map(f => f.id))
		const candidates = new Map<string, FileItem>()
		for (const f of [...found.values(), ...head.items]) {
			if (!present.has(f.id) && !loaded.has(f.id)) candidates.set(f.id, f)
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
		const left = targets.filter(id => !found.has(id))
		if (left.length) o.leave?.(left)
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
