interface CacheRun {
	seq: number
	pending: Promise<void> | null
}

/** A value fetched from the server and shared by every component under the same key. The newest refresh wins. */
export function useSharedCache<T>(key: string, fetch: () => Promise<T>, initial: () => T) {
	const value = useState<T>(key, initial)
	const loaded = useState(`${key}-loaded`, () => false)
	const run = useState<CacheRun>(`${key}-run`, () => markRaw({ seq: 0, pending: null }))

	/** Fetches again. Resolves once the newest refresh has landed, so callers never see older data after awaiting. */
	function refresh(): Promise<void> {
		const r = run.value
		const seq = ++r.seq
		const pending = (async () => {
			try {
				const fresh = await fetch()
				if (seq === r.seq) {
					value.value = fresh
					loaded.value = true
					return
				}
			}
			catch (e) {
				if (seq === r.seq) throw e
			}
			await r.pending
		})()
		r.pending = pending
		pending.then(
			() => { if (r.pending === pending) r.pending = null },
			() => { if (r.pending === pending) r.pending = null },
		)
		return pending
	}

	/** Loads once: joins a request already in flight and does nothing when loaded. */
	function ensure(): Promise<void> {
		if (loaded.value) return Promise.resolve()
		return run.value.pending ?? refresh()
	}

	return { value, loaded, refresh, ensure }
}
