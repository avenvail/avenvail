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
	const toast = useToast()
	const { t } = useI18n()

	const testing = ref(false)
	const testRun = ref<RunDetail | null>(null)
	const needsTag = computed(() => o.findNode(o.definition.value?.trigger.type)?.id === 'avenvail.core.tag-added')
	const testStates = computed(() => testRun.value ? Object.fromEntries(testRun.value.steps.map(s => [s.stepId, s])) : undefined)
	const testStep = computed(() => testRun.value && o.selected.value ? testRun.value.steps.find(s => s.stepId === o.selected.value) : undefined)
	const testHistory = computed(() => testRun.value && o.selected.value ? testRun.value.history.filter(h => h.stepId === o.selected.value) : [])
	const testExternal = computed(() => {
		const nodes = (o.definition.value?.steps ?? []).map(s => o.findNode(s.type))
		return { processing: nodes.some(n => n?.externalProcessing), mutations: nodes.some(n => n?.externalMutation) }
	})

	async function start(fileId: string, tagId: string | null, switches: TestSwitches) {
		testing.value = true
		try {
			await o.flush()
			const { runId } = (await Api.testWorkflow({ path: { id: o.id() }, body: { fileId, tagId, ...switches } })).data
			o.onStarted()
			live.cancel()
			await poll(runId)
		}
		catch (e) {
			o.fromProblem(e)
			toast.add({ title: t('automations.test.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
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
			toast.add({ title: t('automations.run.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	const testOpenRun = computed(() => !!testRun.value && openRunStates.includes(testRun.value.run.state))
	const live = useLiveRefresh(async (signal) => { if (testRunId) await poll(testRunId, signal) }, {
		events: ['runs.changed'],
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
		testStates,
		testStep,
		testHistory,
		testExternal,
		start,
		clear,
	}
}
