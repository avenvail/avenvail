import * as Api from '~/api/generated'

interface WorkflowDraftOptions {
	id: () => string
	loadNodes: () => Promise<unknown>
	/** Called after undo or redo replaces the definition, before the save is scheduled. */
	onRestored: () => void
}

function withPositions(d: WorkflowDefinition, saved: WorkflowLayout | null): WorkflowLayout {
	const positions = { ...saved?.positions }
	const auto = layoutGraph(new WorkflowGraph(d))
	for (const [stepId, at] of auto) positions[stepId] ??= at
	return { ...saved, positions }
}

/** The workflow's draft: loading, the debounced and sequenced draft save, and undo history. */
export function useWorkflowDraft(o: WorkflowDraftOptions) {
	const toast = useToast()
	const { t } = useI18n()

	const workflow = ref<WorkflowItem | null>(null)
	const definition = ref<WorkflowDefinition | null>(null)
	const layout = ref<WorkflowLayout>({ positions: {} })
	const serverIssues = ref<ValidationIssue[]>([])
	const shapes = ref(new Map<string, StepShape>())
	const loadError = ref<unknown>(null)
	const editKey = ref(0)
	const saveState = ref<'saved' | 'saving' | 'failed'>('saved')

	function applyValidation(result: { issues: ValidationIssue[], steps: StepShape[] }) {
		serverIssues.value = result.issues
		shapes.value = new Map(result.steps.map(s => [s.stepId, s]))
	}

	function applyIssues(issues: ValidationIssue[]) {
		serverIssues.value = issues
	}

	async function load() {
		try {
			const [detail] = await Promise.all([Api.getWorkflow({ path: { id: o.id() } }).then(r => r.data as WorkflowDetail), o.loadNodes()])
			detail.draft.trigger.settings ??= {}
			workflow.value = detail.workflow
			definition.value = detail.draft
			layout.value = withPositions(detail.draft, detail.layout)
			applyValidation(detail)
			resetHistory()
			loadError.value = null
		}
		catch (e) {
			loadError.value = e
		}
	}

	/** Loads the server's draft again once nothing is waiting to be saved. */
	async function reload() {
		await load()
		saveState.value = 'saved'
	}

	let saveTimer: ReturnType<typeof setTimeout> | null = null
	let saveSeq = 0
	let pending: Promise<void> | null = null

	function changed(coalesce = false) {
		if (!workflow.value) return
		workflow.value.draftChanged = true
		record(coalesce)
		schedule()
	}

	function moved() {
		record(false)
		schedule()
	}

	function schedule() {
		saveState.value = 'saving'
		if (saveTimer) clearTimeout(saveTimer)
		saveTimer = setTimeout(() => {
			saveTimer = null
			pending = save()
		}, 500)
	}

	async function save() {
		if (!definition.value) return
		const seq = ++saveSeq
		try {
			const { data: result } = await Api.saveWorkflowDraft({ path: { id: o.id() }, body: { definition: definition.value, layout: layout.value } })
			if (seq === saveSeq && !saveTimer) {
				applyValidation(result)
				saveState.value = 'saved'
			}
		}
		catch (e) {
			if (seq === saveSeq && !saveTimer) {
				saveState.value = 'failed'
				toast.add({ title: t('automations.saveError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
			}
		}
	}

	async function flush() {
		if (saveTimer) {
			clearTimeout(saveTimer)
			saveTimer = null
			pending = save()
		}
		await pending
	}

	/** Drops a scheduled save without sending it. */
	function cancelSave() {
		if (saveTimer) clearTimeout(saveTimer)
		saveTimer = null
	}

	/** Drops a scheduled save and waits for one already sent. */
	async function settle() {
		cancelSave()
		await pending
	}

	onBeforeRouteLeave(flush)

	function beforeUnload(e: BeforeUnloadEvent) {
		if (saveState.value === 'saved') return
		flush()
		e.preventDefault()
	}

	onMounted(() => window.addEventListener('beforeunload', beforeUnload))
	onBeforeUnmount(() => window.removeEventListener('beforeunload', beforeUnload))

	const undoStack = ref<string[]>([])
	const redoStack = ref<string[]>([])
	let snapshot = ''
	let lastRecord = 0

	function currentSnapshot() {
		return JSON.stringify({ definition: definition.value, layout: layout.value })
	}

	function resetHistory() {
		undoStack.value = []
		redoStack.value = []
		snapshot = currentSnapshot()
	}

	function record(coalesce: boolean) {
		const next = currentSnapshot()
		if (next === snapshot) return
		const now = Date.now()
		if (!coalesce || now - lastRecord > 1000 || !undoStack.value.length) {
			undoStack.value = [...undoStack.value.slice(-99), snapshot]
		}
		redoStack.value = []
		lastRecord = coalesce ? now : 0
		snapshot = next
	}

	function restore(state: string) {
		const parsed = JSON.parse(state) as { definition: WorkflowDefinition, layout: WorkflowLayout }
		definition.value = parsed.definition
		layout.value = parsed.layout
		snapshot = state
		lastRecord = 0
		editKey.value++
		o.onRestored()
		if (workflow.value) workflow.value.draftChanged = true
		schedule()
	}

	function undo() {
		const previous = undoStack.value.at(-1)
		if (previous === undefined) return
		undoStack.value = undoStack.value.slice(0, -1)
		redoStack.value = [...redoStack.value, currentSnapshot()]
		restore(previous)
	}

	function redo() {
		const next = redoStack.value.at(-1)
		if (next === undefined) return
		redoStack.value = redoStack.value.slice(0, -1)
		undoStack.value = [...undoStack.value, currentSnapshot()]
		restore(next)
	}

	return {
		workflow,
		definition,
		layout,
		serverIssues: computed(() => serverIssues.value),
		shapes: computed(() => shapes.value),
		loadError: computed(() => loadError.value),
		editKey: computed(() => editKey.value),
		saveState: computed(() => saveState.value),
		canUndo: computed(() => undoStack.value.length > 0),
		canRedo: computed(() => redoStack.value.length > 0),
		load,
		reload,
		applyIssues,
		changed,
		moved,
		flush,
		cancelSave,
		settle,
		undo,
		redo,
	}
}
