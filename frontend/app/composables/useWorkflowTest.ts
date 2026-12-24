import * as Api from '~/api/generated'

type TestSwitches = { externalProcessing: boolean, externalMutations: boolean }

interface WorkflowTestOptions {
	id: () => string
	definition: Readonly<Ref<WorkflowDefinition | null>>
	findNode: (type: string | undefined) => NodeItem | undefined
	selected: Readonly<Ref<string | null>>
	/** Saves pending draft edits before a test starts. */
	flush: () => Promise<void>
	/** Shows the issues from a rejected test. */
	fromProblem: (e: unknown) => void
	/** Called once the server accepted the test, before its first result is read. */
	onStarted: () => void
}

/** A test run of the draft: starting it, following its result live, and only ever showing the latest one. */
export function useWorkflowTest(o: WorkflowTestOptions) {
	const notifyError = useErrorToast()
	const { t } = useI18n()

	const testing = ref(false)
	const testRun = ref<RunDetail | null>(null)
	const triggerId = computed(() => o.findNode(o.definition.value?.trigger.type)?.id)
	const needsTag = computed(() => triggerId.value === 'avenvail.core.tag-added')
	const sampleBody = computed(() => triggerId.value === 'avenvail.core.webhook')
	const sampleEmail = computed(() => !!o.definition.value && startsFromEmail(o.definition.value))
	const minimalHistory = computed(() => !!o.definition.value && (o.definition.value.options?.history ?? defaultHistory(o.definition.value)) === 'minimal')
	const needsFile = computed(() => {
		const files = o.definition.value?.trigger.settings?.files ?? 'none'
		if (triggerId.value === 'avenvail.core.upload-quarantined' || sampleEmail.value) return false
		if (triggerId.value === 'avenvail.core.schedule' || sampleBody.value) return files !== 'none'
		return true
	})
	const testStates = computed(() => testRun.value ? Object.fromEntries(testRun.value.steps.map(s => [s.stepId, s])) : undefined)
	const testStep = computed(() => testRun.value && o.selected.value ? testRun.value.steps.find(s => s.stepId === o.selected.value) : undefined)
	const testHistory = computed(() => testRun.value && o.selected.value ? testRun.value.history.filter(h => h.stepId === o.selected.value) : [])
	const testExternal = computed(() => {
		const nodes = (o.definition.value?.steps ?? []).map(s => o.findNode(s.type))
		return { processing: nodes.some(n => n?.externalProcessing), mutations: nodes.some(n => n?.externalMutation) }
	})

	async function start(fileId: string | null, tagId: string | null, switches: TestSwitches, body?: unknown, email?: string) {
		testing.value = true
		try {
			await o.flush()
			const { runId } = (await Api.testWorkflow({ path: { id: o.id() }, body: { fileId, tagId, ...switches, body, email } })).data
			o.onStarted()
			live.cancel()
			await poll(runId)
		}
		catch (e) {
			o.fromProblem(e)
			notifyError(t('automations.test.error'), e)
		}
		finally {
			testing.value = false
		}
	}

	let testRunId: string | null = null
	async function poll(runId: string, signal?: AbortSignal) {
		testRunId = runId
		try {
			const fresh = (await Api.getWorkflowRun({ path: { id: runId }, signal })).data as RunDetail
			if (testRunId === runId) testRun.value = fresh
		}
		catch (e) {
			if (signal?.aborted || testRunId !== runId) return
			notifyError(t('automations.run.loadError'), e)
		}
	}

	const testOpenRun = computed(() => !!testRun.value && openRunStates.includes(testRun.value.run.state))
	const live = useLiveRefresh(async (signal) => { if (testRunId) await poll(testRunId, signal) }, {
		events: ['runs.changed', 'runs.progress'],
		active: () => !!testRunId,
		matches: change => !!testRunId && (change.runIds?.includes(testRunId) ?? false),
		fallback: 2000,
		polling: () => testOpenRun.value,
	})

	function clear() {
		live.cancel()
		testRunId = null
		testRun.value = null
	}

	onBeforeUnmount(clear)

	return {
		testing: computed(() => testing.value),
		testRun: computed(() => testRun.value),
		needsTag,
		needsFile,
		sampleBody,
		sampleEmail,
		minimalHistory,
		testStates,
		testStep,
		testHistory,
		testExternal,
		start,
		clear,
	}
}
