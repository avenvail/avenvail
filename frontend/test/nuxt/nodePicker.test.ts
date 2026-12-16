import { afterEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import seed from '../../demo/public/demo-seed.json'
import { withSetup } from './helpers'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => vi.mocked(fn) as unknown as Fn
const apis = [Api.listWorkflowNodes, Api.listRecentWorkflowNodes, Api.listConnections, Api.listConnectionTypes, Api.listInstanceConnections]

afterEach(() => {
	clearNuxtData()
	clearNuxtState()
	for (const fn of apis) mocked(fn).mockReset()
})

interface Setup {
	nodes?: unknown[]
	recent?: string[]
	connections?: 'none' | 'fail'
	instance?: { key: string, offers: string[][] }[] | 'fail'
}

async function picker(context: Partial<PickerContext> = {}, setup: Setup = {}) {
	mocked(Api.listWorkflowNodes).mockResolvedValue({ data: { items: setup.nodes ?? seed.catalog.nodes } })
	mocked(Api.listRecentWorkflowNodes).mockResolvedValue({ data: { items: setup.recent ?? [] } })
	if (setup.connections === 'fail') mocked(Api.listConnections).mockRejectedValue(new Error('offline'))
	else mocked(Api.listConnections).mockResolvedValue({ data: { items: [] } })
	mocked(Api.listConnectionTypes).mockResolvedValue({ data: { items: [], capabilities: [] } })
	if (setup.instance === 'fail') mocked(Api.listInstanceConnections).mockRejectedValue(new Error('offline'))
	else mocked(Api.listInstanceConnections).mockResolvedValue({ data: { items: setup.instance ?? [{ key: 'media@1', offers: [] }, { key: 'transcription@1', offers: [] }] } })
	const { result } = await withSetup(() => useNodePicker(() => ({ kind: 'step', workflowKind: 'library', isAdmin: false, sourceOutputs: [], ...context })))
	await result.prepare()
	return result
}

const ids = (entries: PickerEntry[]) => entries.map(e => e.node.id)
const statusOf = (p: Awaited<ReturnType<typeof picker>>, id: string) => p.entries.value.find(e => e.node.id === id)!.needs.map(n => n.status)

describe('useNodePicker', () => {
	it('groups steps by what they are for, in the browser order', async () => {
		const p = await picker()
		expect(p.categories.value.map(c => c.id)).toEqual(['files', 'images', 'video-and-audio', 'ai-and-text', 'data', 'logic', 'share-and-notify', 'storage'])
		expect(p.categories.value.every(c => c.icon.startsWith('i-lucide-'))).toBe(true)
		expect(ids(p.byCategory('video-and-audio'))).toContain('avenvail.transcription.save-subtitles')
	})

	it('suggests the steps the previous step names for the port first', async () => {
		const p = await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'next' })
		expect(ids(p.suggested.value).slice(0, 3)).toEqual(['avenvail.transcription.save-subtitles', 'avenvail.ai.summarize', 'avenvail.core.add-attachment'])
	})

	it('suggests nothing after a branch where the work did not happen, or after an error', async () => {
		const outputs = seed.catalog.nodes.find(n => n.id === 'avenvail.transcription.transcribe')!.outputs as NodeOutput[]
		expect((await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'no-speech', sourceOutputs: outputs })).suggested.value).toEqual([])
		clearNuxtState()
		expect((await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'error', sourceOutputs: outputs })).suggested.value).toEqual([])
	})

	it('never suggests trashing a file that has no copy', async () => {
		const yes = await picker({ sourceNode: 'avenvail.core.already-in-library', sourcePort: 'yes' })
		expect(ids(yes.suggested.value)[0]).toBe('avenvail.core.add-tags')
		clearNuxtState()
		const no = await picker({ sourceNode: 'avenvail.core.already-in-library', sourcePort: 'no' })
		expect(ids(no.suggested.value)).not.toContain('avenvail.core.trash')
	})

	it('leaves out suggested steps that are not installed', async () => {
		const p = await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'next' }, { nodes: seed.catalog.nodes.filter(n => n.id !== 'avenvail.ai.summarize') })
		expect(ids(p.suggested.value).slice(0, 2)).toEqual(['avenvail.transcription.save-subtitles', 'avenvail.core.add-attachment'])
	})

	it('keeps suggestions out of recently used', async () => {
		const p = await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'next' }, { recent: ['avenvail.transcription.save-subtitles', 'avenvail.core.rename'] })
		const { suggested, recent } = p.featured(4)
		expect(ids(suggested)).toContain('avenvail.transcription.save-subtitles')
		expect(ids(recent)).toEqual(['avenvail.core.rename'])
	})

	it('finds a renamed step first by its old name', async () => {
		const p = await picker()
		const renamed: Record<string, string> = {
			'Resize': 'avenvail.images.resize',
			'Auto-crop': 'avenvail.images.auto-crop',
			'Strip metadata': 'avenvail.images.strip-metadata',
			'Remove metadata': 'avenvail.media.remove-metadata',
			'Modify audio': 'avenvail.media.modify-audio',
			'Already in library': 'avenvail.core.already-in-library',
		}
		for (const [old, id] of Object.entries(renamed)) expect([old, p.search(old)[0]?.node.id]).toEqual([old, id])
	})

	it('still finds steps by words spread over their name and description', async () => {
		const p = await picker()
		expect(ids(p.search('compress smaller'))).toEqual(expect.arrayContaining(['avenvail.images.compress', 'avenvail.media.compress-video']))
		expect(ids(p.search('image location'))).toContain('avenvail.images.strip-metadata')
		expect(ids(p.search('file exact'))).toContain('avenvail.core.already-in-library')
	})

	it('only shows a connection as ready once it is known to be there', async () => {
		const failed = await picker({}, { connections: 'fail' })
		expect(statusOf(failed, 'avenvail.media.compress-video')).toEqual(['unknown'])
		expect(statusOf(failed, 'avenvail.transcription.transcribe')).toEqual(['unknown'])
		expect(statusOf(failed, 'avenvail.ai.summarize')).toEqual(['unknown'])
		clearNuxtState()
		const none = await picker()
		expect(statusOf(none, 'avenvail.media.compress-video')).toEqual(['missing'])
		expect(statusOf(none, 'avenvail.ai.summarize')).toEqual(['missing'])
	})

	it('stops counting an instance default when checking it again fails', async () => {
		const p = await picker({}, { instance: [{ key: 'media@1', offers: [] }, { key: 'transcription@1', offers: [['segments']] }] })
		expect(statusOf(p, 'avenvail.transcription.transcribe')).toEqual(['ready'])
		mocked(Api.listInstanceConnections).mockRejectedValue(new Error('offline'))
		await p.prepare()
		expect(statusOf(p, 'avenvail.transcription.transcribe')).toEqual(['unknown'])
	})

	it('counts an instance default the person may use', async () => {
		const p = await picker({}, { instance: [{ key: 'media@1', offers: [['poster']] }, { key: 'transcription@1', offers: [['segments']] }] })
		expect(statusOf(p, 'avenvail.transcription.transcribe')).toEqual(['ready'])
		expect(statusOf(p, 'avenvail.media.compress-video')).toEqual(['missing'])
		clearNuxtState()
		const unknown = await picker({}, { instance: 'fail' })
		expect(statusOf(unknown, 'avenvail.transcription.transcribe')).toEqual(['unknown'])
		expect(statusOf(unknown, 'avenvail.ai.summarize')).toEqual(['missing'])
	})
})
