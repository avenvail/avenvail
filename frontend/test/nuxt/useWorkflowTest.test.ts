import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

type LiveOptions = { matches: (change: { runIds?: string[] }) => boolean, active: () => boolean, polling: () => boolean }
type Load = (signal: AbortSignal) => Promise<unknown>
const live = vi.hoisted(() => ({ refreshes: [] as { load: Load, options: LiveOptions, controller: AbortController }[] }))

mockNuxtImport('useLiveRefresh', () => (load: Load, options: LiveOptions) => {
	const refresh = { load, options, controller: new AbortController() }
	live.refreshes.push(refresh)
	return { refresh: () => load(refresh.controller.signal), cancel: () => refresh.controller.abort() }
})

const testWorkflow = vi.mocked(Api.testWorkflow) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>
const getRun = vi.mocked(Api.getWorkflowRun) as unknown as ReturnType<typeof vi.fn<(options: { path: { id: string }, signal?: AbortSignal }) => Promise<unknown>>>

function run(id: string, state: RunState = 'running', stepId = 'a'): { data: RunDetail } {
	return {
		data: {
			run: { id, state, subjectFileName: 'a.txt' },
			steps: [{ stepId, state: 'succeeded' }],
			history: [{ stepId, message: id }],
		} as unknown as RunDetail,
	}
}

function node(id: string, patch: Partial<NodeItem> = {}): NodeItem {
	return { type: `${id}@1`, id, ...patch } as unknown as NodeItem
}

const nodes = new Map([
	node('avenvail.core.manual'),
	node('avenvail.core.tag-added'),
	node('avenvail.core.schedule'),
	node('avenvail.core.webhook'),
	node('avenvail.core.email-received'),
	node('avenvail.core.rename'),
	node('avenvail.ai.classify', { externalProcessing: true }),
].map(n => [n.type, n]))

const cleanups: (() => void)[] = []

async function setup(trigger = 'avenvail.core.manual@1', settings: Record<string, unknown> = {}) {
	const definition = ref<WorkflowDefinition | null>({
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: trigger, settings },
		steps: [{ id: 'a', type: 'avenvail.core.rename@1', settings: {} }],
		edges: [],
	} as WorkflowDefinition)
	const selected = ref<string | null>(null)
	const flush = vi.fn(async () => {})
	const fromProblem = vi.fn()
	const onStarted = vi.fn()
	const { result, unmount } = await withSetup(() => useWorkflowTest({
		id: () => 'w1',
		definition,
		findNode: type => type ? nodes.get(type) : undefined,
		selected,
		flush,
		fromProblem,
		onStarted,
	}))
	cleanups.push(unmount)
	return { test: result, definition, selected, flush, fromProblem, onStarted }
}

/** Delivers a runs.changed event the way the live refresh would. */
async function emit(runIds: string[]) {
	const refresh = live.refreshes.at(-1)!
	refresh.controller = new AbortController()
	if (refresh.options.active() && refresh.options.matches({ runIds })) await refresh.load(refresh.controller.signal)
}

const switches = { externalProcessing: false, externalMutations: false }

beforeEach(() => {
	testWorkflow.mockReset()
	getRun.mockReset()
	live.refreshes.length = 0
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useWorkflowTest', () => {
	it('saves the draft, starts the test and shows its run', async () => {
		const { test, selected, flush, onStarted } = await setup()
		testWorkflow.mockResolvedValue({ data: { runId: 'r1' } })
		getRun.mockResolvedValue(run('r1'))

		await test.start('f1', null, switches)

		expect(flush.mock.invocationCallOrder[0]).toBeLessThan(testWorkflow.mock.invocationCallOrder[0]!)
		expect(onStarted).toHaveBeenCalledTimes(1)
		expect(test.testRun.value?.run.id).toBe('r1')
		expect(test.testStates.value?.a?.state).toBe('succeeded')
		expect(test.testStep.value).toBeUndefined()
		selected.value = 'a'
		expect(test.testStep.value?.stepId).toBe('a')
		expect(test.testHistory.value).toHaveLength(1)
		expect(test.testing.value).toBe(false)
	})

	it('keeps the newer test when an older run answers late', async () => {
		const { test } = await setup()
		const older = deferred<unknown>()
		testWorkflow.mockResolvedValueOnce({ data: { runId: 'old' } }).mockResolvedValueOnce({ data: { runId: 'new' } })
		getRun.mockReturnValueOnce(older.promise).mockResolvedValueOnce(run('new'))

		const first = test.start('f1', null, switches)
		await vi.waitFor(() => expect(getRun).toHaveBeenCalledTimes(1))
		await test.start('f2', null, switches)
		older.resolve(run('old'))
		await first

		expect(test.testRun.value?.run.id).toBe('new')
	})

	it('reloads the run only for changes to it, and stops after clearing', async () => {
		const { test } = await setup()
		testWorkflow.mockResolvedValue({ data: { runId: 'r1' } })
		getRun.mockResolvedValueOnce(run('r1')).mockResolvedValueOnce(run('r1', 'succeeded'))
		await test.start('f1', null, switches)

		expect(live.refreshes.at(-1)!.options.polling()).toBe(true)

		await emit(['other'])
		expect(getRun).toHaveBeenCalledTimes(1)

		await emit(['r1'])
		expect(test.testRun.value?.run.state).toBe('succeeded')
		expect(live.refreshes.at(-1)!.options.polling()).toBe(false)

		test.clear()
		await emit(['r1'])
		expect(getRun).toHaveBeenCalledTimes(2)
		expect(test.testRun.value).toBeNull()
	})

	it('does not show a run that answers after the test was cleared', async () => {
		const { test } = await setup()
		const answer = deferred<unknown>()
		testWorkflow.mockResolvedValue({ data: { runId: 'r1' } })
		getRun.mockReturnValueOnce(answer.promise)

		const starting = test.start('f1', null, switches)
		await vi.waitFor(() => expect(getRun).toHaveBeenCalledTimes(1))
		test.clear()
		answer.resolve(run('r1'))
		await starting

		expect(test.testRun.value).toBeNull()
	})

	it('shows the issues of a rejected test', async () => {
		const { test, fromProblem, onStarted } = await setup()
		const error = new Error('invalid')
		testWorkflow.mockRejectedValue(error)

		await test.start('f1', null, switches)

		expect(fromProblem).toHaveBeenCalledWith(error)
		expect(onStarted).not.toHaveBeenCalled()
		expect(test.testing.value).toBe(false)
		expect(test.testRun.value).toBeNull()
	})

	it('asks for a tag only for a tag trigger, and flags external steps', async () => {
		const manual = await setup()
		expect(manual.test.needsTag.value).toBe(false)
		expect(manual.test.testExternal.value).toEqual({ processing: false, mutations: false })
		manual.definition.value!.steps.push({ id: 'b', type: 'avenvail.ai.classify@1', settings: {} } as StepDefinition)
		expect(manual.test.testExternal.value).toEqual({ processing: true, mutations: false })

		const tagged = await setup('avenvail.core.tag-added@1')
		expect(tagged.test.needsTag.value).toBe(true)
	})

	it('cancels a slow refresh of the old run when a new test starts', async () => {
		const { test } = await setup()
		const slow = deferred<unknown>()
		testWorkflow.mockResolvedValueOnce({ data: { runId: 'old' } }).mockResolvedValueOnce({ data: { runId: 'new' } })
		getRun.mockResolvedValueOnce(run('old')).mockReturnValueOnce(slow.promise).mockResolvedValueOnce(run('new'))
		await test.start('f1', null, switches)

		const refreshing = emit(['old'])
		const signal = getRun.mock.calls[1]![0].signal!
		await test.start('f2', null, switches)

		expect(signal.aborted).toBe(true)
		expect(test.testRun.value?.run.id).toBe('new')
		slow.reject(new DOMException('aborted', 'AbortError'))
		await refreshing
		expect(test.testRun.value?.run.id).toBe('new')
	})

	it('asks for a file only when the trigger runs on one, and a body only for webhooks', async () => {
		expect((await setup()).test.needsFile.value).toBe(true)
		const schedule = await setup('avenvail.core.schedule@1')
		expect(schedule.test.needsFile.value).toBe(false)
		expect(schedule.test.sampleBody.value).toBe(false)
		schedule.definition.value!.trigger.settings = { files: 'search' }
		expect(schedule.test.needsFile.value).toBe(true)

		const hook = await setup('avenvail.core.webhook@1')
		expect(hook.test.needsFile.value).toBe(false)
		expect(hook.test.sampleBody.value).toBe(true)
		expect((await setup('avenvail.core.webhook@1', { files: 'request' })).test.needsFile.value).toBe(true)
	})

	it('offers a sample email instead of requiring a file, and says when results stay hidden', async () => {
		const { test, definition } = await setup('avenvail.core.email-received@1')
		expect([test.needsFile.value, test.sampleEmail.value, test.minimalHistory.value]).toEqual([false, true, true])
		definition.value!.options = { history: 'standard' }
		expect(test.minimalHistory.value).toBe(false)
		definition.value = { ...definition.value!, trigger: { type: 'avenvail.core.manual@1' }, options: { history: 'minimal' } }
		expect([test.sampleEmail.value, test.minimalHistory.value]).toEqual([false, true])
	})

	it('sends the sample body and no file for a webhook test', async () => {
		const { test } = await setup('avenvail.core.webhook@1')
		testWorkflow.mockResolvedValue({ data: { runId: 'r1' } })
		getRun.mockResolvedValue(run('r1'))

		await test.start(null, null, switches, { name: 'Ada' })

		expect(testWorkflow).toHaveBeenCalledWith({ path: { id: 'w1' }, body: { fileId: null, tagId: null, ...switches, body: { name: 'Ada' } } })
	})
})
