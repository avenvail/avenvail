interface FileSelectionOptions {
	files: () => FileItem[]
	hasMore: () => boolean
	lookup: (ids: string[]) => Promise<Map<string, FileItem>>
	/** Changes whenever the list is reloaded for a new view. */
	generation: () => number
}

type QueryPatch = Record<string, string | undefined>

/**
 * The selected files, kept in step with the `file` and `preview` query parameters, with selected files that are not
 * loaded (beyond the current page) kept as extras while they still match the view.
 */
export function useFileSelectionState(o: FileSelectionOptions) {
	const route = useRoute()
	const router = useRouter()
	const selection = useFileSelection(() => o.files().map(f => f.id))

	let pendingQuery: QueryPatch | null = null
	let writingQuery = false
	async function patchQuery(patch: QueryPatch) {
		pendingQuery = { ...pendingQuery, ...patch }
		if (writingQuery) return
		writingQuery = true
		try {
			while (pendingQuery) {
				const next = pendingQuery
				pendingQuery = null
				await router.replace({ query: { ...route.query, ...next } })
			}
		}
		finally {
			writingQuery = false
		}
	}

	const extras = ref(new Map<string, FileItem>())
	const checkMode = ref(false)
	const inspectorOpen = ref(true)
	const routeFile = computed(() => typeof route.query.file === 'string' ? route.query.file : null)
	const selectedId = computed({
		get: () => selection.size.value === 1 ? [...selection.ids.value][0]! : null,
		set: (v) => { if (v) selection.only(v); else selection.clear() },
	})
	const multi = computed(() => selection.size.value > 1)
	const selectedFiles = computed(() => {
		const loaded = new Map(o.files().map(f => [f.id, f]))
		return [...selection.ids.value].map(id => loaded.get(id) ?? extras.value.get(id)).filter((f): f is FileItem => !!f)
	})

	watch(routeFile, (id) => {
		if (writingQuery) return
		checkMode.value = false
		inspectorOpen.value = true
		if (id && !(selection.size.value === 1 && selection.has(id))) selection.only(id)
		else if (!id && selection.size.value === 1) selection.clear()
	}, { immediate: true })
	watch(selection.size, (n) => { if (!n) inspectorOpen.value = true })
	watch(selectedId, (id) => { if (id !== routeFile.value) patchQuery({ file: id ?? undefined }) })

	/** Files that left the view while selected alone, so the inspector stays open; they drop out once more are selected. */
	const gone = new Set<string>()
	function forget(id: string) {
		if (extras.value.delete(id)) extras.value = new Map(extras.value)
		if (!selection.has(id)) return
		if (multi.value) selection.replace([...selection.ids.value].filter(x => x !== id))
		else gone.add(id)
	}
	watch(selection.ids, (ids) => {
		if (ids.size < 2 || !gone.size) return
		const loaded = new Set(o.files().map(f => f.id))
		const stale = [...ids].filter(id => gone.has(id) && !loaded.has(id))
		for (const id of ids) if (!stale.includes(id)) gone.delete(id)
		if (stale.length) {
			stale.forEach(id => gone.delete(id))
			selection.replace([...ids].filter(id => !stale.includes(id)))
		}
	})

	/** A new folder: start from the file named in the URL, if any. */
	function reset() {
		extras.value = new Map()
		gone.clear()
		selection.replace(routeFile.value ? [routeFile.value] : [], routeFile.value)
	}

	/** After the view's filters change, keep only selected files that still match, loaded or not. */
	async function prune() {
		const seq = o.generation()
		const loaded = new Set(o.files().map(f => f.id))
		const missing = [...selection.ids.value].filter(id => !loaded.has(id))
		const kept: FileItem[] = []
		if (missing.length && o.hasMore()) {
			try {
				kept.push(...(await o.lookup(missing)).values())
			}
			catch {
				return
			}
		}
		if (seq !== o.generation()) return
		extras.value = new Map(kept.map(f => [f.id, f]))
		const keep = new Set(kept.map(f => f.id))
		selection.replace([...selection.ids.value].filter(id => loaded.has(id) || keep.has(id)))
	}

	const previewId = computed(() => typeof route.query.preview === 'string' ? route.query.preview : null)
	const previewItems = computed(() => {
		const id = previewId.value
		const files = o.files()
		return id && multi.value && selection.has(id) ? files.filter(f => selection.has(f.id)) : files
	})
	function openPreview(id: string) {
		patchQuery({ preview: id })
	}
	function closePreview() {
		const id = previewId.value
		if (id && !multi.value) selection.only(id)
		patchQuery({ preview: undefined })
	}
	function previewDetails(id: string) {
		selection.only(id)
		inspectorOpen.value = true
		patchQuery({ preview: undefined })
	}

	return {
		selection,
		selectedId,
		selectedFiles,
		multi,
		checkMode,
		inspectorOpen,
		reset,
		prune,
		forget,
		previewId,
		previewItems,
		openPreview,
		closePreview,
		previewDetails,
	}
}
