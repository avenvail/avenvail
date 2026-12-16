import { afterEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import seed from '../../demo/public/demo-seed.json'
import { withSetup } from './helpers'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => vi.mocked(fn) as unknown as Fn

afterEach(() => {
	clearNuxtData()
	clearNuxtState()
	for (const fn of [Api.listWorkflowNodes, Api.listRecentWorkflowNodes, Api.listConnections, Api.listConnectionTypes]) mocked(fn).mockReset()
})

async function picker(context: Partial<PickerContext> = {}) {
	mocked(Api.listWorkflowNodes).mockResolvedValue({ data: { items: seed.catalog.nodes } })
	mocked(Api.listRecentWorkflowNodes).mockResolvedValue({ data: { items: [] } })
	mocked(Api.listConnections).mockResolvedValue({ data: { items: [] } })
	mocked(Api.listConnectionTypes).mockResolvedValue({ data: { items: [], capabilities: [] } })
	const { result } = await withSetup(() => useNodePicker(() => ({ kind: 'step', workflowKind: 'library', isAdmin: true, sourceOutputs: [], ...context })))
	await result.prepare()
	return result
}

describe('useNodePicker', () => {
	it('groups steps by what they are for, in the browser order', async () => {
		const p = await picker()
		expect(p.categories.value.map(c => c.id)).toEqual(['files', 'images', 'video-and-audio', 'ai-and-text', 'data', 'logic', 'share-and-notify', 'storage'])
		expect(p.categories.value.every(c => c.icon.startsWith('i-lucide-'))).toBe(true)
		expect(p.byCategory('video-and-audio').map(e => e.node.id)).toContain('avenvail.transcription.save-subtitles')
	})

	it('suggests the steps the previous step names first', async () => {
		const p = await picker({ sourceNode: 'avenvail.transcription.transcribe' })
		expect(p.suggested.value.slice(0, 3).map(e => e.node.id)).toEqual(['avenvail.transcription.save-subtitles', 'avenvail.ai.summarize', 'avenvail.core.add-attachment'])
	})

	it('finds a renamed step by its old name', async () => {
		const p = await picker()
		expect(p.search('Already in library')[0]?.name).toBe('Check if file exists')
		expect(p.search('Strip metadata').map(e => e.name)).toContain('Remove image metadata')
	})
})
