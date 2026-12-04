import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

type SaveCall = { body: { definition: WorkflowDefinition, layout: WorkflowLayout } }
const getWorkflow = vi.mocked(Api.getWorkflow) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>
const saveDraft = vi.mocked(Api.saveWorkflowDraft) as unknown as ReturnType<typeof vi.fn<(options: SaveCall) => Promise<unknown>>>

function definition(name = 'start.txt'): WorkflowDefinition {
	return {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.manual@1' },
		steps: [{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name } }],
		edges: [{ from: 'trigger', to: 'rename' }],
	} as WorkflowDefinition
}

function issue(message: string): ValidationIssue {
	return { severity: 'error', code: 'test', message } as ValidationIssue
}

function saved(...issues: ValidationIssue[]) {
	return { data: { issues, steps: [] } }
}

const cleanups: (() => void)[] = []

async function setup() {
	getWorkflow.mockResolvedValue({ data: { workflow: { id: 'w1', draftChanged: false }, draft: definition(), layout: null, issues: [], steps: [] } })
	const onRestored = vi.fn()
	const { result, unmount } = await withSetup(() => useWorkflowDraft({ id: () => 'w1', loadNodes: async () => {}, onRestored }))
	cleanups.push(unmount)
	await result.load()
	vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] })
	return { draft: result, onRestored }
}

function rename(draft: Awaited<ReturnType<typeof setup>>['draft'], name: string) {
	draft.definition.value!.steps[0]!.settings.name = name
}

beforeEach(() => {
	saveDraft.mockReset()
	getWorkflow.mockReset()
})

afterEach(() => {
	vi.useRealTimers()
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useWorkflowDraft', () => {
	it('loads the draft with a position for every step and a clean history', async () => {
		const { draft } = await setup()
		expect(draft.workflow.value?.id).toBe('w1')
		expect(Object.keys(draft.layout.value.positions ?? {}).sort()).toEqual(['rename', 'trigger'])
		expect(draft.canUndo.value).toBe(false)
		expect(draft.loadError.value).toBeNull()
	})

	it('keeps the error when the draft fails to load', async () => {
		getWorkflow.mockRejectedValue(new Error('gone'))
		const { result, unmount } = await withSetup(() => useWorkflowDraft({ id: () => 'w1', loadNodes: async () => {}, onRestored: () => {} }))
		cleanups.push(unmount)
		await result.load()
		expect(result.loadError.value).toBeInstanceOf(Error)
	})

	it('saves several quick edits once, half a second after the last', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved(issue('needs a name')))

		rename(draft, 'a.txt')
		draft.changed(true)
		await vi.advanceTimersByTimeAsync(300)
		rename(draft, 'ab.txt')
		draft.changed(true)
		expect(draft.saveState.value).toBe('saving')
		expect(draft.workflow.value?.draftChanged).toBe(true)
		await vi.advanceTimersByTimeAsync(500)

		expect(saveDraft).toHaveBeenCalledTimes(1)
		expect(saveDraft.mock.calls[0]![0].body.definition.steps[0]!.settings.name).toBe('ab.txt')
		expect(draft.saveState.value).toBe('saved')
		expect(draft.serverIssues.value.map(i => i.message)).toEqual(['needs a name'])
	})

	it('ignores a late answer to an earlier save once a newer save answered', async () => {
		const { draft } = await setup()
		const first = deferred<unknown>()
		saveDraft.mockReturnValueOnce(first.promise).mockResolvedValueOnce(saved(issue('newer')))

		rename(draft, '')
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		rename(draft, 'second.txt')
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		expect(draft.serverIssues.value.map(i => i.message)).toEqual(['newer'])

		first.resolve(saved(issue('name is required')))
		await vi.advanceTimersByTimeAsync(0)
		expect(draft.serverIssues.value.map(i => i.message)).toEqual(['newer'])
		expect(draft.saveState.value).toBe('saved')
	})

	it('ignores an answer that arrives while a newer edit waits to be saved', async () => {
		const { draft } = await setup()
		const first = deferred<unknown>()
		saveDraft.mockReturnValueOnce(first.promise)

		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		draft.changed()
		first.reject(new Error('offline'))
		await vi.advanceTimersByTimeAsync(0)

		expect(draft.saveState.value).toBe('saving')
	})

	it('marks a failed latest save', async () => {
		const { draft } = await setup()
		saveDraft.mockRejectedValue(new Error('offline'))
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		expect(draft.saveState.value).toBe('failed')
	})

	it('sends a waiting save at once on flush and waits for it', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved())
		draft.changed()
		await draft.flush()
		expect(saveDraft).toHaveBeenCalledTimes(1)
		expect(draft.saveState.value).toBe('saved')
	})

	it('drops a waiting save and waits for one in flight when settling', async () => {
		const { draft } = await setup()
		const inFlight = deferred<unknown>()
		saveDraft.mockReturnValueOnce(inFlight.promise)
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		draft.changed()

		let settled = false
		const settling = draft.settle().then(() => { settled = true })
		await vi.advanceTimersByTimeAsync(1000)
		expect(settled).toBe(false)
		inFlight.resolve(saved())
		await settling
		expect(saveDraft).toHaveBeenCalledTimes(1)
	})

	it('drops a waiting save without sending it on cancel', async () => {
		const { draft } = await setup()
		draft.changed()
		draft.cancelSave()
		await vi.advanceTimersByTimeAsync(1000)
		expect(saveDraft).not.toHaveBeenCalled()
	})

	it('undoes and redoes edits, then saves what was restored', async () => {
		const { draft, onRestored } = await setup()
		saveDraft.mockResolvedValue(saved())
		rename(draft, 'one.txt')
		draft.changed()
		rename(draft, 'two.txt')
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		const editKey = draft.editKey.value

		draft.undo()
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('one.txt')
		expect(onRestored).toHaveBeenCalledTimes(1)
		expect(draft.editKey.value).toBe(editKey + 1)
		expect(draft.canRedo.value).toBe(true)
		await vi.advanceTimersByTimeAsync(500)
		expect(saveDraft.mock.calls.at(-1)![0].body.definition.steps[0]!.settings.name).toBe('one.txt')

		draft.redo()
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('two.txt')
		draft.undo()
		draft.undo()
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('start.txt')
		expect(draft.canUndo.value).toBe(false)
	})

	it('folds typing within a second into one undo step', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved())
		for (const name of ['a', 'ab', 'abc']) {
			rename(draft, name)
			draft.changed(true)
			await vi.advanceTimersByTimeAsync(200)
		}
		await vi.advanceTimersByTimeAsync(1200)
		rename(draft, 'abcd')
		draft.changed(true)

		draft.undo()
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('abc')
		draft.undo()
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('start.txt')
	})

	it('keeps the last 100 undo steps', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved())
		for (let i = 0; i < 105; i++) {
			rename(draft, `n${i}`)
			draft.changed()
		}
		let steps = 0
		while (draft.canUndo.value) {
			draft.undo()
			steps++
		}
		expect(steps).toBe(100)
		expect(draft.definition.value!.steps[0]!.settings.name).toBe('n4')
	})

	it('asks before the tab closes with edits not saved yet, and sends them at once', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved())
		const unload = () => {
			const event = new Event('beforeunload', { cancelable: true })
			window.dispatchEvent(event)
			return event.defaultPrevented
		}
		expect(unload()).toBe(false)

		draft.changed()
		expect(unload()).toBe(true)
		expect(saveDraft).toHaveBeenCalledTimes(1)
		await vi.advanceTimersByTimeAsync(0)
		expect(draft.saveState.value).toBe('saved')
		expect(unload()).toBe(false)
	})
})
