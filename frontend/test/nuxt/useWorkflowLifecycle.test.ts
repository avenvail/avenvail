import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

const mocks = vi.hoisted(() => ({ navigateTo: vi.fn(), downloadJson: vi.fn() }))
mockNuxtImport('navigateTo', () => mocks.navigateTo)
mockNuxtImport('downloadJson', () => mocks.downloadJson)

type Fn = ReturnType<typeof vi.fn<() => Promise<unknown>>>
const publishWorkflow = vi.mocked(Api.publishWorkflow) as unknown as Fn
const discardDraft = vi.mocked(Api.discardWorkflowDraft) as unknown as Fn
const enableWorkflow = vi.mocked(Api.enableWorkflow) as unknown as Fn
const deleteWorkflow = vi.mocked(Api.deleteWorkflow) as unknown as Fn
const exportWorkflow = vi.mocked(Api.exportWorkflow) as unknown as Fn

function item(patch: Partial<WorkflowItem> = {}): WorkflowItem {
	return { id: 'w1', name: 'Sort Screenshots!', enabled: false, draftChanged: true, publishedRevision: null, ...patch } as WorkflowItem
}

const cleanups: (() => void)[] = []

async function setup(blocked = false) {
	const calls: string[] = []
	const workflow = ref<WorkflowItem | null>(item())
	const options = {
		flush: vi.fn(async () => { calls.push('flush') }),
		settle: vi.fn(async () => { calls.push('settle') }),
		cancelSave: vi.fn(() => { calls.push('cancelSave') }),
		reload: vi.fn(async () => { calls.push('reload') }),
		blocked: vi.fn(() => {
			calls.push('blocked')
			return blocked
		}),
		fromProblem: vi.fn(),
		onDiscarded: vi.fn(() => { calls.push('onDiscarded') }),
	}
	const { result, unmount } = await withSetup(() => useWorkflowLifecycle({ id: () => 'w1', workflow, ...options }))
	cleanups.push(unmount)
	return { lifecycle: result, workflow, calls, ...options }
}

function track(calls: string[], name: string, fn: Fn, value: () => Promise<unknown>) {
	fn.mockImplementation(() => {
		calls.push(name)
		return value()
	})
}

beforeEach(() => {
	for (const fn of [publishWorkflow, discardDraft, enableWorkflow, deleteWorkflow, exportWorkflow, mocks.navigateTo, mocks.downloadJson]) fn.mockReset()
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useWorkflowLifecycle', () => {
	it('saves the draft and checks it before publishing', async () => {
		const { lifecycle, workflow, calls } = await setup()
		track(calls, 'publish', publishWorkflow, async () => ({ data: item({ publishedRevision: 1, draftChanged: false }) }))

		await lifecycle.publish()

		expect(calls).toEqual(['flush', 'blocked', 'publish'])
		expect(workflow.value?.publishedRevision).toBe(1)
		expect(lifecycle.publishing.value).toBe(false)
	})

	it('does not publish a draft with errors', async () => {
		const { lifecycle } = await setup(true)
		await lifecycle.publish()
		expect(publishWorkflow).not.toHaveBeenCalled()
		expect(lifecycle.publishing.value).toBe(false)
	})

	it('shows the issues of a rejected publish', async () => {
		const { lifecycle, workflow, fromProblem } = await setup()
		const error = new Error('invalid')
		publishWorkflow.mockRejectedValue(error)
		await lifecycle.publish()
		expect(fromProblem).toHaveBeenCalledWith(error)
		expect(workflow.value?.publishedRevision).toBeNull()
	})

	it('discards only after the save in flight lands, then loads the published draft', async () => {
		const { lifecycle, calls } = await setup()
		track(calls, 'discard', discardDraft, async () => ({}))
		lifecycle.discardOpen.value = true

		await lifecycle.discard()

		expect(calls).toEqual(['settle', 'discard', 'onDiscarded', 'reload'])
		expect(lifecycle.discardOpen.value).toBe(false)
	})

	it('keeps the draft and the dialog when discarding fails', async () => {
		const { lifecycle, onDiscarded, reload } = await setup()
		discardDraft.mockRejectedValue(new Error('offline'))
		lifecycle.discardOpen.value = true

		await lifecycle.discard()

		expect(onDiscarded).not.toHaveBeenCalled()
		expect(reload).not.toHaveBeenCalled()
		expect(lifecycle.discardOpen.value).toBe(true)
	})

	it('drops a waiting save before deleting, then leaves the editor', async () => {
		const { lifecycle, calls } = await setup()
		track(calls, 'delete', deleteWorkflow, async () => ({}))
		lifecycle.deleteOpen.value = true

		await lifecycle.remove()

		expect(calls).toEqual(['cancelSave', 'delete'])
		expect(lifecycle.deleteOpen.value).toBe(false)
		expect(mocks.navigateTo).toHaveBeenCalledWith('/automations')
	})

	it('replaces the workflow with the server answer when enabling', async () => {
		const { lifecycle, workflow } = await setup()
		enableWorkflow.mockResolvedValue({ data: item({ enabled: true }) })
		await lifecycle.setEnabled(true)
		expect(workflow.value?.enabled).toBe(true)
		expect(lifecycle.toggling.value).toBe(false)
	})

	it('saves the draft and names the template after the workflow', async () => {
		const { lifecycle, calls } = await setup()
		const template = { name: 'Sort Screenshots!' }
		track(calls, 'export', exportWorkflow, async () => ({ data: template }))

		await lifecycle.downloadTemplate()

		expect(calls).toEqual(['flush', 'export'])
		expect(mocks.downloadJson).toHaveBeenCalledWith(template, 'sort-screenshots.avenvail-template.json')
	})
})
