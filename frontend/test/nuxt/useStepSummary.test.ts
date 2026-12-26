import { flushPromises } from '@vue/test-utils'
import type { vi } from 'vitest'
import { beforeEach, describe, expect, it } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

type Mock = ReturnType<typeof vi.fn<() => Promise<unknown>>>
const api = Api as unknown as Record<string, Mock>

const nodes = [
	{ id: 'avenvail.core.move-to-folder', type: 'avenvail.core.move-to-folder@1', name: 'Move to folder' },
	{ id: 'avenvail.core.add-tags', type: 'avenvail.core.add-tags@1', name: 'Add tags' },
	{ id: 'avenvail.core.set-field', type: 'avenvail.core.set-field@1', name: 'Set field' },
	{ id: 'avenvail.core.file-uploaded', type: 'avenvail.core.file-uploaded@1', name: 'File uploaded' },
	{ id: 'avenvail.core.file-processed', type: 'avenvail.core.file-processed@1', name: 'File processing completed' },
	{ id: 'avenvail.core.paste-saved', type: 'avenvail.core.paste-saved@1', name: 'Paste saved' },
	{ id: 'avenvail.core.wait', type: 'avenvail.core.wait@1', name: 'Wait' },
	{ id: 'avenvail.core.tag-added', type: 'avenvail.core.tag-added@1', name: 'Tag added' },
	{
		id: 'avenvail.media.compress-video', type: 'avenvail.media.compress-video@1', name: 'Compress video',
		settings: { properties: { quality: { 'x-summary': true, 'x-choices': [{ value: 'smaller', label: 'Smaller file' }, { value: 'higher', label: 'Higher quality' }] } } },
	},
	{
		id: 'avenvail.media.trim-video', type: 'avenvail.media.trim-video@1', name: 'Trim video',
		settings: { properties: { start: { 'x-summary': true, 'x-type': 'duration' }, end: { 'x-summary': true, 'x-type': 'duration' } } },
	},
]

function step(type: string, settings: Record<string, unknown>) {
	return { id: 'step', type, settings } as unknown as StepDefinition
}

beforeEach(() => {
	for (const name of ['listWorkflowNodes', 'listFolders', 'listTags', 'listFields']) api[name]!.mockReset()
	api.listWorkflowNodes!.mockImplementation(async () => ({ data: { items: nodes } }))
	api.listTags!.mockImplementation(async () => ({ data: { items: [{ id: 't1', name: 'receipt' }] } }))
	api.listFields!.mockImplementation(async () => ({ data: [{ id: 'fd1', key: 'vendor', label: 'Vendor', type: 'text' }] }))
	clearNuxtState()
})

async function setup() {
	const { result } = await withSetup(() => ({ summary: useStepSummary(), nodes: useWorkflowNodes() }))
	await result.nodes.load()
	return (s: StepDefinition) => result.summary.summarize(s, x => x)
}

describe('useStepSummary', () => {
	it('names the values of the email a file came from like the value picker does', async () => {
		const { result } = await withSetup(() => useStepSummary())
		expect(result.refText('subject.email.messageId', x => x)).toBe('Email › Message ID')
		expect(result.value({ template: '{{ trigger.file.email.messageId | optional }}' }, x => x)).toBe('{Message ID}')
	})

	it('loads folders instead of calling a chosen folder "All files"', async () => {
		const folders = deferred<unknown>()
		api.listFolders!.mockImplementation(() => folders.promise)
		const summarize = await setup()
		const move = step('avenvail.core.move-to-folder@1', { folder: { id: 'f2' } })
		expect(summarize(move)).toBe('')
		expect(api.listFolders).toHaveBeenCalledOnce()
		folders.resolve({ data: { items: [{ id: 'f1', name: 'Receipts', parentId: null }, { id: 'f2', name: '2026', parentId: 'f1' }] } })
		await flushPromises()
		expect(summarize(move)).toBe('To Receipts/2026')
	})

	async function waitIn(zone: string) {
		await withSetup(() => {
			// The composable reads what an ancestor provides, so the page's zone goes on the app here.
			useNuxtApp().vueApp.provide(workflowZoneKey, computed(() => zone))
		})
		const summarize = await setup()
		return (value: string) => summarize(step('avenvail.core.wait@1', { until: value })).replace(/\s/g, ' ')
	}

	it('shows a date the browser can\'t place as written', async () => {
		const until = await waitIn('Factory')
		expect(until('2027-01-15T21:30:00Z')).toBe('Until 2027-01-15T21:30:00Z')
		expect(until('2027-01-15T09:00')).toBe('Until Jan 15, 2027, 9:00 AM')
		expect(until('2027-01-15')).toBe('Until Jan 15, 2027')
		expect(until('2027-01-15 09:00')).toBe('Until 2027-01-15 09:00')
		expect(until('Jan 15, 2027')).toBe('Until Jan 15, 2027')
	})

	it('shows a fixed Wait in the workflow zone, and a date or local time as written', async () => {
		const until = await waitIn('Asia/Kathmandu')
		expect(until('2027-01-15T21:30:00Z')).toBe('Until Jan 16, 2027, 3:15 AM')
		expect(until('2027-01-15T09:00')).toBe('Until Jan 15, 2027, 9:00 AM')
		expect(until('2027-01-15')).toBe('Until Jan 15, 2027')
	})

	it('names a summarized choice by its label', async () => {
		const summarize = await setup()
		expect(summarize(step('avenvail.media.compress-video@1', { quality: 'higher' }))).toBe('Higher quality')
	})

	it('writes summarized durations out', async () => {
		const summarize = await setup()
		expect(summarize(step('avenvail.media.trim-video@1', { start: 'PT5S', end: 'PT1M30S' }))).toBe('5 seconds · 1 minute 30 seconds')
	})

	it('still says "All files" when no folder is chosen', async () => {
		const summarize = await setup()
		expect(summarize(step('avenvail.core.move-to-folder@1', { folder: null }))).toBe('To All files')
		expect(api.listFolders).not.toHaveBeenCalled()
	})

	it('says nothing for a folder that no longer exists', async () => {
		api.listFolders!.mockImplementation(async () => ({ data: { items: [] } }))
		const summarize = await setup()
		const move = step('avenvail.core.move-to-folder@1', { folder: { id: 'gone' } })
		summarize(move)
		await flushPromises()
		expect(summarize(move)).toBe('')
	})

	describe('with the original\'s folder', () => {
		const properties = {
			name: { 'x-placeholder': 'Keep the name' },
			folder: { 'x-type': 'folder', 'x-editor': 'folder', 'x-editor-with': ['originalFolder'] },
			originalFolder: { 'x-type': 'boolean', 'title': 'Same folder as the original file' },
		}
		const move = { id: 'avenvail.core.move-to-folder', type: 'avenvail.core.move-to-folder@1', name: 'Move to folder', settings: { properties } }

		it('names it even when a deleted folder is still set', async () => {
			api.listWorkflowNodes!.mockImplementation(async () => ({ data: { items: [move] } }))
			api.listFolders!.mockImplementation(async () => ({ data: { items: [] } }))
			const summarize = await setup()
			expect(summarize(step(move.type, { folder: { id: 'gone' }, originalFolder: true }))).toBe('To Same folder as the original file')
		})

		it('counts a section as set up when only that option is on', async () => {
			const { result } = await withSetup(() => useStepSummary())
			const node = move as unknown as Parameters<typeof result.sectionSummary>[0]
			const fields = [['name', properties.name], ['folder', properties.folder]] as unknown as Parameters<typeof result.sectionSummary>[1]
			expect(result.sectionSummary(node, fields, { originalFolder: true }, x => x)).toBe('Keep the name, Same folder as the original file')
		})
	})

	it('loads tags to name the chosen ones', async () => {
		const summarize = await setup()
		const add = step('avenvail.core.add-tags@1', { tags: [{ id: 't1' }] })
		summarize(add)
		await flushPromises()
		expect(summarize(add)).toBe('receipt')
	})

	it('loads fields to name the chosen one', async () => {
		const summarize = await setup()
		const set = step('avenvail.core.set-field@1', { field: { id: 'fd1' } })
		summarize(set)
		await flushPromises()
		expect(summarize(set)).toBe('Vendor')
	})

	it('loads folders and tags for trigger summaries', async () => {
		const folders = deferred<unknown>()
		const tags = deferred<unknown>()
		api.listFolders!.mockImplementation(() => folders.promise)
		api.listTags!.mockImplementation(() => tags.promise)
		const summarize = await setup()
		const uploaded = step('avenvail.core.file-uploaded@1', { folder: { id: 'f1' } })
		const pasted = step('avenvail.core.paste-saved@1', { kind: 'code', folder: { id: 'f1' } })
		const tagged = step('avenvail.core.tag-added@1', { tags: [{ id: 't1' }] })
		expect([summarize(uploaded), summarize(pasted), summarize(tagged)]).toEqual(['', '', ''])
		folders.resolve({ data: { items: [{ id: 'f1', name: 'Receipts', parentId: null }] } })
		tags.resolve({ data: { items: [{ id: 't1', name: 'receipt' }] } })
		await flushPromises()
		expect(summarize(uploaded)).toContain('Receipts')
		expect(summarize(pasted)).toContain('Receipts')
		expect(summarize(tagged)).toBe('receipt')
	})

	it('summarizes File processing completed like File uploaded', async () => {
		api.listFolders!.mockImplementation(async () => ({ data: { items: [{ id: 'f1', name: 'Clips', parentId: null }] } }))
		const summarize = await setup()
		const processed = step('avenvail.core.file-processed@1', { folder: { id: 'f1' } })
		summarize(processed)
		await flushPromises()
		expect(summarize(processed)).toBe(summarize(step('avenvail.core.file-uploaded@1', { folder: { id: 'f1' } })))
		expect(summarize(processed)).toContain('Clips')
	})

	it('says "Any tag" only when no tag is chosen', async () => {
		const summarize = await setup()
		expect(summarize(step('avenvail.core.tag-added@1', { tags: [] }))).toBe('Any tag')
		expect(api.listTags).not.toHaveBeenCalled()
	})
})
