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

function zoneOverride(d: WorkflowDefinition | null, scope: 'workflow' | 'schedule') {
	const value = scope === 'workflow' ? d?.options?.timeZone : d?.trigger.settings?.timeZone
	return typeof value === 'string' && value ? value : d?.schemaVersion === 1 ? 'UTC' : null
}

function publishedZone(d: WorkflowDefinition | null) {
	return zoneOverride(d, 'schedule') ?? zoneOverride(d, 'workflow')
}

/** The workflow's draft: loading, the debounced and sequenced draft save, and undo history. */
export function useWorkflowDraft(o: WorkflowDraftOptions) {
	const notifyError = useErrorToast()
	const { t } = useI18n()

	const workflow = ref<WorkflowItem | null>(null)
	const definition = ref<WorkflowDefinition | null>(null)
	const layout = ref<WorkflowLayout>({ positions: {} })
	const serverIssues = ref<ValidationIssue[]>([])
	const shapes = ref(new Map<string, StepShape>())
	const loadError = ref<unknown>(null)
	const editKey = ref(0)
	const saveState = ref<'saved' | 'saving' | 'failed'>('saved')
	const legacyDates = ref(false)
	const inheritedZone = ref<WorkflowDetail['timeZone']>(null)
	const publishedScheduleZone = ref<string | null>(null)
	let published: string | undefined
	let originalSettings: WorkflowDefinition['trigger']['settings']

	// An unpublished draft has no revision to compare against after a reload.
	const upgradeKey = computed(() => `avenvail:workflow-date-upgrade:${o.id()}`)

	function replaceDefinition(draft: WorkflowDefinition) {
		// The step inspector needs a settings object even when the original JSON omitted it.
		originalSettings = draft.trigger.settings
		draft.trigger.settings ??= {}
		definition.value = draft
	}

	function forSave(draft: WorkflowDefinition) {
		if (originalSettings == null && !Object.keys(draft.trigger.settings ?? {}).length) {
			return { ...draft, trigger: { ...draft.trigger, settings: originalSettings } }
		}
		return draft
	}

	function onPublished() {
		if (!definition.value) return
		published = JSON.stringify(forSave(definition.value))
		publishedScheduleZone.value = publishedZone(definition.value)
		legacyDates.value = definition.value.schemaVersion === 1
		writeStored(upgradeKey.value, null)
	}

	function setZone(scope: 'workflow' | 'schedule', value: string | null) {
		if (!definition.value) return
		// Pin any other legacy default before applying an explicit choice to inherit.
		if (definition.value.schemaVersion === 1) {
			definition.value = upgradeWorkflowDefinition(definition.value)
			const trigger = definition.value.trigger
			// The normal upgrade leaves an implicit UTC schedule alone if the workflow was also UTC.
			if (scope === 'workflow' && trigger.type.startsWith('avenvail.core.schedule@') && !trigger.settings?.timeZone) {
				(trigger.settings ??= {}).timeZone = 'UTC'
			}
		}
		const d = definition.value
		const settings = scope === 'workflow' ? (d.options ??= {}) : (d.trigger.settings ??= {})
		if (value) settings.timeZone = value
		else {
			delete settings.timeZone
			if (scope === 'workflow' && !Object.keys(settings).length) delete d.options
		}
		changed()
	}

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
			legacyDates.value = (detail.published ?? detail.draft).schemaVersion === 1 || (!detail.published && readStored(upgradeKey.value) === '1')
			published = JSON.stringify(detail.published)
			inheritedZone.value = zoneOverride(detail.draft, 'workflow') ? null : detail.timeZone
			// nextRunAt belongs to the published revision even when the draft's overrides differ.
			publishedScheduleZone.value = !detail.workflow.draftChanged && detail.scheduleTimeZone
				? detail.scheduleTimeZone.id
				: publishedZone(detail.published)
			workflow.value = detail.workflow
			replaceDefinition(detail.draft)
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
			const { data: result } = await Api.saveWorkflowDraft({ path: { id: o.id() }, body: { definition: forSave(definition.value), layout: layout.value } })
			if (seq === saveSeq && !saveTimer) {
				if (result.upgradedDefinition) {
					replaceDefinition(result.upgradedDefinition as unknown as WorkflowDefinition)
					snapshot = currentSnapshot()
				}
				if (legacyDates.value && definition.value.schemaVersion === 2 && workflow.value?.publishedRevision == null) {
					writeStored(upgradeKey.value, '1')
				}
				applyValidation(result)
				saveState.value = 'saved'
			}
		}
		catch (e) {
			if (seq === saveSeq && !saveTimer) {
				saveState.value = 'failed'
				notifyError(t('automations.saveError'), e)
			}
		}
	}

	async function flush() {
		if (saveTimer || saveState.value === 'failed') {
			if (saveTimer) clearTimeout(saveTimer)
			saveTimer = null
			saveState.value = 'saving'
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
		// Undo edits, not the migration. Only discarding the draft restores version 1.
		definition.value = definition.value?.schemaVersion === 2 ? upgradeWorkflowDefinition(parsed.definition) : parsed.definition
		layout.value = parsed.layout
		snapshot = currentSnapshot()
		lastRecord = 0
		editKey.value++
		o.onRestored()
		if (workflow.value) workflow.value.draftChanged = JSON.stringify(forSave(definition.value)) !== published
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
		inheritedZone,
		publishedScheduleZone,
		workflowZone: computed(() => zoneOverride(definition.value, 'workflow')),
		scheduleZone: computed(() => zoneOverride(definition.value, 'schedule')),
		setZone,
		legacyDates: computed(() => legacyDates.value),
		onPublished,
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
