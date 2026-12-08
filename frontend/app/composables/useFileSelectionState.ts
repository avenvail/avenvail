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
	/** A file the inspector shows that is not in the view, such as one moved out of it: it is never part of the selection. */
	const departed = ref<string | null>(null)
	const routeFile = computed(() => typeof route.query.file === 'string' ? route.query.file : null)
	const selectedId = computed({
		get: () => selection.size.value === 1 ? [...selection.ids.value][0]! : departed.value,
		set: (v) => {
			departed.value = null
			if (v) focus(v)
			else selection.clear()
		},
	})

	/** Selects one file if it is in the view; otherwise only the inspector shows it. */
	function focus(id: string) {
		if (o.files().some(f => f.id === id) || extras.value.has(id)) {
			selection.only(id)
			return
		}
		selection.clear()
		departed.value = id
	}
	const multi = computed(() => selection.size.value > 1)
	const selectedFiles = computed(() => {
		const loaded = new Map(o.files().map(f => [f.id, f]))
		return [...selection.ids.value].map(id => loaded.get(id) ?? extras.value.get(id)).filter((f): f is FileItem => !!f)
	})

	watch(routeFile, (id) => {
		if (writingQuery) return
		checkMode.value = false
		inspectorOpen.value = true
		if (id && !(selection.size.value === 1 && selection.has(id)) && departed.value !== id) focus(id)
		else if (!id) {
			departed.value = null
			if (selection.size.value === 1) selection.clear()
		}
	}, { immediate: true })
	watch(o.files, (files) => {
		const id = departed.value
		if (id && !selection.size.value && files.some(f => f.id === id)) selection.only(id)
	})
	watch(selection.size, (n) => { if (!n) inspectorOpen.value = true })
	watch(selectedId, (id) => { if (id !== routeFile.value) patchQuery({ file: id ?? undefined }) })

	function forget(id: string) {
		if (extras.value.delete(id)) extras.value = new Map(extras.value)
		if (!selection.has(id)) return
		if (selection.size.value === 1 && inspectorOpen.value) departed.value = id
		selection.replace([...selection.ids.value].filter(x => x !== id))
	}
	watch(selection.ids, (ids) => { if (ids.size) departed.value = null })
	watch(inspectorOpen, (open) => {
		if (open || !departed.value) return
		departed.value = null
		inspectorOpen.value = true
	})

	/** A new folder: show the file named in the URL, if any, and select it once the new list has loaded it. */
	function reset() {
		extras.value = new Map()
		selection.clear()
		departed.value = routeFile.value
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
		const lone = selection.size.value === 1 ? [...selection.ids.value][0]! : null
		selection.replace([...selection.ids.value].filter(id => loaded.has(id) || keep.has(id)))
		if (lone && !selection.size.value && inspectorOpen.value) departed.value = lone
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
		if (id && !multi.value) focus(id)
		patchQuery({ preview: undefined })
	}
	function previewDetails(id: string) {
		focus(id)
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
