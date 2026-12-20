import * as Api from '~/api/generated'

interface FileDetailOptions {
	id: () => string
	/** The file's automation status as the list knows it; a change reloads the file. */
	automation: () => FileAutomationStatus | null | undefined
	/** While true, live changes wait and are applied once it turns false. */
	paused: () => boolean
	/** Called when a poll or refresh brings a newer file the list should know about. */
	onChanged: (file: FileDetail) => void
}

/** One file's details: loading, the text preview, and keeping it current from live events or polling. */
export function useFileDetail(o: FileDetailOptions) {
	const { t } = useI18n()

	const file = ref<FileDetail | null>(null)
	const loadError = ref<string | null>(null)
	const textPreview = ref<string | null>(null)

	const previewBytes = 64 * 1024

	let loading = 0

	async function load() {
		const seq = ++loading
		loadError.value = null
		try {
			const fresh = (await Api.getFile({ path: { id: o.id() } })).data as FileDetail
			if (seq !== loading) return
			file.value = fresh
		}
		catch (e) {
			if (seq !== loading) return
			file.value = null
			loadError.value = problemMessage(e)
		}
	}

	let textLoads = 0

	async function loadText() {
		const seq = ++textLoads
		textPreview.value = null
		const f = file.value
		if (!f) return
		const kind = previewKind(f.mimeType)
		const documentText = kind === 'document' ? documentTextUrl(f) : null
		const text = kind === 'text'
			? await textSnippet(f.id, f.contentUrl, previewBytes, f.mimeType)
			: documentText ? await textSnippet(documentText, documentText, previewBytes) : null
		if (seq === textLoads) textPreview.value = text
	}

	watch(() => file.value ? `${file.value.id}:${file.value.revision}:${documentTextUrl(file.value)}` : null, loadText)
	watch(o.id, load, { immediate: true })

	const previews = computed(() => file.value?.processing.filter(r => r.processor !== transcriptionProcessor) ?? [])
	const previewFailed = computed(() => previews.value.find(r => r.state === 'failed') ?? null)
	const previewPending = computed(() => previews.value.some(r => r.state === 'queued'))
	const failedKind = computed(() => processingKind(previewFailed.value ? [previewFailed.value] : []))
	const pendingKind = computed(() => processingKind(previews.value.filter(r => r.state === 'queued')))

	const live = useLiveEvents()
	let pollTimer: ReturnType<typeof setTimeout> | undefined
	let polls = 0
	watch([previewPending, live.connected], ([pending, connected]) => {
		clearTimeout(pollTimer)
		if (!pending) {
			polls = 0
			return
		}
		if (connected || polls++ >= 24) return
		pollTimer = setTimeout(async () => {
			const id = o.id()
			try {
				const fresh = (await Api.getFile({ path: { id } })).data as FileDetail
				if (file.value?.id === id) file.value = fresh
				if (!fresh.processing.some(r => r.state === 'queued' && r.processor !== transcriptionProcessor)) o.onChanged(fresh)
			}
			catch { /* the next load shows the error */ }
		}, 5000)
	}, { immediate: true })
	onBeforeUnmount(() => clearTimeout(pollTimer))

	const runs = computed(() => file.value?.runs ?? [])
	const runsKey = computed(() => automationKey(automationOf(runs.value)))

	async function refresh(notify: boolean) {
		const id = o.id()
		try {
			const fresh = (await Api.getFile({ path: { id } })).data as FileDetail
			if (file.value?.id !== id) return
			file.value = fresh
			if (notify) o.onChanged(fresh)
		}
		catch { /* the next load shows the error */ }
	}

	watch(() => automationKey(o.automation()), (key) => {
		if (file.value?.id === o.id() && key !== runsKey.value) refresh(false)
	})

	let runTimer: ReturnType<typeof setTimeout> | undefined
	let runDelay = 2000

	function pollRuns() {
		clearTimeout(runTimer)
		if (live.connected.value || !runsKey.value.startsWith('running')) return
		const id = o.id()
		runTimer = setTimeout(async () => {
			try {
				const status = (await fetchAutomation([id])).get(id)
				if (o.id() !== id) return
				if (automationKey(status) !== runsKey.value) await refresh(true)
			}
			catch { /* try again on the next poll */ }
			runDelay = Math.min(runDelay * 1.5, 5000)
			pollRuns()
		}, runDelay)
	}

	watch([o.id, runsKey, live.connected], () => {
		runDelay = 2000
		pollRuns()
	}, { immediate: true })
	onBeforeUnmount(() => clearTimeout(runTimer))

	let staleWhileRenaming = false
	watch(o.paused, (now) => {
		if (now || !staleWhileRenaming) return
		staleWhileRenaming = false
		liveRefresh()
	})
	function liveRefresh() {
		if (!file.value || file.value.id !== o.id()) return
		if (o.paused()) {
			staleWhileRenaming = true
			return
		}
		refresh(false)
	}
	const mentions = (change: LiveChange) => change.fileIds?.includes(o.id()) ?? false
	live.on('files.changed', (change) => { if (mentions(change)) liveRefresh() })
	live.on('runs.changed', (change) => { if (mentions(change)) liveRefresh() })
	live.on('runs.progress', (change) => { if (mentions(change)) liveRefresh() })
	live.on('files.removed', (change) => {
		if (!mentions(change) || file.value?.id !== o.id()) return
		file.value = null
		loadError.value = t('fileDetail.removed')
	})
	live.onResync(liveRefresh)

	return {
		file,
		loadError,
		textPreview,
		previewBytes,
		previewFailed,
		previewPending,
		failedKind,
		pendingKind,
		runs,
		load,
		loadText,
	}
}
