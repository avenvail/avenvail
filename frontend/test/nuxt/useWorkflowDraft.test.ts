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

async function setup(draft = definition(), published: WorkflowDefinition | null = definition()) {
	getWorkflow.mockResolvedValue({ data: { workflow: { id: 'w1', draftChanged: false, publishedRevision: published ? 1 : null }, draft, published, layout: null, issues: [], steps: [] } })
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
	it('pins the schedule to UTC when the first legacy edit changes the workflow zone', async () => {
		const { draft } = await setup({ ...definition(), trigger: { type: 'avenvail.core.schedule@1' } })
		draft.setZone('workflow', 'Europe/London')
		expect(draft.scheduleZone.value).toBe('UTC')
		expect(draft.definition.value?.trigger.settings?.timeZone).toBe('UTC')
		saveDraft.mockResolvedValue(saved())
		await draft.flush()
	})

	it('keeps the published zone for the next run while the draft changes its overrides', async () => {
		const original = { ...definition(), options: { timeZone: 'America/Chicago' }, trigger: { type: 'avenvail.core.schedule@1' } }
		const { draft } = await setup(original, original)
		expect(draft.workflowZone.value).toBe('America/Chicago')
		expect(draft.scheduleZone.value).toBe('UTC')
		draft.setZone('schedule', null)
		expect(draft.definition.value?.schemaVersion).toBe(2)
		expect(draft.scheduleZone.value).toBeNull()
		expect(draft.publishedScheduleZone.value).toBe('UTC')
		saveDraft.mockResolvedValue(saved())
		await draft.flush()
		draft.onPublished()
		expect(draft.publishedScheduleZone.value).toBe('America/Chicago')
		draft.setZone('workflow', null)
		expect(draft.workflowZone.value).toBeNull()
		expect(draft.definition.value?.options).toBeUndefined()
		await draft.flush()
	})

	it('uses the inherited zone from workflow detail even when returning to it after edits', async () => {
		const { draft } = await setup()
		const timeZone = { id: 'Pacific/Kiritimati', source: 'account' }
		getWorkflow.mockResolvedValue({ data: { workflow: { id: 'w1' }, draft: { ...definition(), schemaVersion: 2 }, timeZone, published: null, layout: null, issues: [], steps: [] } })
		await draft.reload()
		draft.setZone('workflow', 'Europe/London')
		draft.setZone('workflow', null)
		expect(draft.inheritedZone.value).toEqual(timeZone)
		saveDraft.mockResolvedValue(saved())
		await draft.flush()
	})

	it('preserves omitted trigger settings and the published version on layout-only saves and undo', async () => {
		const { draft } = await setup()
		saveDraft.mockResolvedValue(saved())
		draft.layout.value.positions!.rename = { x: 400, y: 300 }
		draft.moved()
		await draft.flush()
		expect(JSON.parse(JSON.stringify(saveDraft.mock.calls[0]![0].body.definition))).toStrictEqual(definition())
		draft.undo()
		await draft.flush()
		expect(draft.workflow.value?.draftChanged).toBe(false)
		expect(draft.legacyDates.value).toBe(true)
		expect(draft.definition.value?.schemaVersion).toBe(1)
	})

	it('adopts upgraded settings on save and keeps the pinned schedule zone across undo, redo and later autosaves', async () => {
		const original = { ...definition(), options: { timeZone: 'America/Chicago' }, trigger: { type: 'avenvail.core.schedule@1' } }
		const { draft } = await setup(original)
		const upgradedDefinition = {
			...definition('renamed.txt'),
			schemaVersion: 2,
			options: original.options,
			trigger: { ...original.trigger, settings: { timeZone: 'UTC' } },
		}
		saveDraft.mockResolvedValueOnce({ data: { ...saved().data, upgradedDefinition } }).mockResolvedValue(saved())
		rename(draft, 'renamed.txt')
		draft.changed()
		await draft.flush()
		expect(draft.definition.value).toEqual(upgradedDefinition)
		expect(draft.legacyDates.value).toBe(true)
		draft.undo()
		await draft.flush()
		expect(saveDraft.mock.calls[1]![0].body.definition).toEqual({ ...upgradedDefinition, steps: definition().steps })
		draft.redo()
		await draft.flush()
		expect(saveDraft.mock.calls[2]![0].body.definition).toEqual(upgradedDefinition)
		draft.onPublished()
		expect(draft.legacyDates.value).toBe(false)
	})

	it('remembers a never-published upgrade across reloads until first publication', async () => {
		const { draft } = await setup(definition(), null)
		const upgradedDefinition: WorkflowDefinition = { ...definition('new.txt'), schemaVersion: 2, options: { timeZone: 'UTC' } }
		saveDraft.mockResolvedValueOnce({ data: { ...saved().data, upgradedDefinition } })
		rename(draft, 'new.txt')
		draft.changed()
		await draft.flush()
		const reopened = await setup(upgradedDefinition, null)
		expect(reopened.draft.legacyDates.value).toBe(true)
		reopened.draft.onPublished()
		expect(localStorage.getItem('avenvail:workflow-date-upgrade:w1')).toBeNull()
	})

	it('recognizes an already upgraded draft and returns to legacy rules when it is discarded', async () => {
		const { draft } = await setup({ ...definition(), schemaVersion: 2 })
		expect(draft.legacyDates.value).toBe(true)
		getWorkflow.mockResolvedValue({ data: { workflow: { id: 'w1', draftChanged: false }, draft: definition(), published: definition(), layout: null, issues: [], steps: [] } })
		await draft.reload()
		expect(draft.definition.value?.schemaVersion).toBe(1)
		expect(draft.legacyDates.value).toBe(true)
		expect(draft.canUndo.value).toBe(false)
	})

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

	it('retries a failed save when the editor flushes before publishing or testing', async () => {
		const { draft } = await setup()
		saveDraft.mockRejectedValue(new Error('offline'))
		draft.changed()
		await vi.advanceTimersByTimeAsync(500)
		expect(draft.saveState.value).toBe('failed')
		saveDraft.mockResolvedValue(saved())
		await draft.flush()
		expect(saveDraft).toHaveBeenCalledTimes(2)
		expect(draft.saveState.value).toBe('saved')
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
