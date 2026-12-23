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
	connections?: 'none' | 'fail' | unknown[]
	instance?: InstanceConnection[] | 'fail'
	types?: boolean
	filters?: Ref<NodePickerFilters>
}

/** A connection of the type and preset that provides the capabilities, with the features given for each. */
function connection(typeId: string, presetId: string | null, features: Record<string, string[]>) {
	return {
		id: `${typeId}:${presetId}`,
		typeId,
		presetId,
		name: presetId ?? typeId,
		features,
		provides: Object.keys(features).map(key => ({ key, id: key.split('@')[0], version: Number(key.split('@')[1]), name: key, features: features[key] })),
	}
}

async function picker(context: Partial<PickerContext> = {}, setup: Setup = {}) {
	mocked(Api.listWorkflowNodes).mockResolvedValue({ data: { items: setup.nodes ?? seed.catalog.nodes } })
	mocked(Api.listRecentWorkflowNodes).mockResolvedValue({ data: { items: setup.recent ?? [] } })
	if (setup.connections === 'fail') mocked(Api.listConnections).mockRejectedValue(new Error('offline'))
	else mocked(Api.listConnections).mockResolvedValue({ data: { items: Array.isArray(setup.connections) ? setup.connections : [] } })
	mocked(Api.listConnectionTypes).mockResolvedValue({ data: setup.types ? seed.catalog.connectionTypes : { items: [], capabilities: [] } })
	if (setup.instance === 'fail') mocked(Api.listInstanceConnections).mockRejectedValue(new Error('offline'))
	else mocked(Api.listInstanceConnections).mockResolvedValue({ data: { items: setup.instance ?? [{ key: 'media@1', offers: [] }, { key: 'transcription@1', offers: [] }] } })
	const { result } = await withSetup(() => useNodePicker(() => ({ kind: 'step', workflowKind: 'library', isAdmin: false, sourceOutputs: [], ...context }), () => setup.filters?.value ?? noFilters))
	await result.prepare()
	return result
}

const ids = (entries: PickerEntry[]) => entries.map(e => e.node.id)
const statusOf = (p: Awaited<ReturnType<typeof picker>>, id: string) => p.entries.value.find(e => e.node.id === id)!.needs.map(n => n.status)

describe('useNodePicker', () => {
	it('groups steps by what they are for, categories and steps by name', async () => {
		const p = await picker()
		expect(p.categories.value.map(c => c.id)).toEqual(['ai-and-text', 'calendars-and-tasks', 'data', 'files', 'images', 'logic', 'share-and-notify', 'smart-home', 'storage', 'video-and-audio'])
		const names = p.byCategory('images').map(e => e.name)
		expect(names).toEqual([...names].sort((a, b) => nameCollator('en').compare(a, b)))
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

const anthropic = 'avenvail.ai.anthropic:anthropic'
const openai = 'avenvail.ai.openai-compatible:openai'

describe('useNodePicker filters', () => {
	it('lists the integrations that can serve a category, once each and by name', async () => {
		const p = await picker({}, { types: true })
		const ai = p.integrations('ai-and-text')
		expect(ai.map(i => i.key)).toEqual(expect.arrayContaining([anthropic, openai, 'avenvail.ai.openai-compatible:ollama', 'avenvail.ocr.worker:avenvail-ocr']))
		expect(new Set(ai.map(i => i.key)).size).toBe(ai.length)
		expect(ai.map(i => i.name)).toEqual([...ai.map(i => i.name)].sort((a, b) => a.localeCompare(b)))
		expect(ai.map(i => i.key)).not.toContain('avenvail.discord.webhook')
		expect(p.integrations('logic')).toEqual([])
		expect(p.integrations('share-and-notify').map(i => i.key)).toEqual(expect.arrayContaining(['avenvail.discord.webhook', 'avenvail.chat.slack', 'avenvail.chat.telegram']))
	})

	it('only lists an integration for a step whose features its type can offer', async () => {
		const p = await picker({}, { types: true })
		const post = p.entries.value.find(e => e.node.id === 'avenvail.core.post-file')!
		expect(post.needs[0]!.integrations).toContain('avenvail.discord.webhook')
		expect(post.needs[0]!.integrations).not.toContain('avenvail.notifications.gotify')
		const classify = p.entries.value.find(e => e.node.id === 'avenvail.ai.classify')!
		expect(classify.needs[0]!.integrations).toContain('avenvail.ai.openai-compatible:ollama')
	})

	it('counts an alternative capability as making a step ready', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'ready', integrations: [] })
		const p = await picker({}, { types: true, filters, connections: [connection('avenvail.ai.openai-compatible', 'ollama', { 'ai.chat@1': [] })] })
		expect(ids(p.visible.value)).toContain('avenvail.ai.classify')
		filters.value = { availability: 'ready', integrations: ['avenvail.ai.openai-compatible:ollama'] }
		expect(ids(p.visible.value)).toContain('avenvail.ai.classify')
		expect(ids(p.visible.value)).not.toContain('avenvail.ai.describe-image')
	})

	it('shows ready steps: no connection, or one of the person\'s fits', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'ready', integrations: [] })
		const p = await picker({}, { types: true, filters, connections: [connection('avenvail.ai.anthropic', 'anthropic', { 'ai.chat@1': ['images'] })] })
		const shown = ids(p.visible.value)
		expect(shown).toEqual(expect.arrayContaining(['avenvail.core.rename', 'avenvail.ai.summarize', 'avenvail.ai.describe-image']))
		expect(shown).not.toContain('avenvail.s3.copy')
		expect(shown).not.toContain('avenvail.core.notify')
		filters.value = { availability: 'setup', integrations: [] }
		expect(ids(p.visible.value)).toEqual(expect.arrayContaining(['avenvail.s3.copy', 'avenvail.core.notify']))
		expect(ids(p.visible.value)).not.toContain('avenvail.core.rename')
		expect(ids(p.visible.value)).not.toContain('avenvail.ai.summarize')
	})

	it('needs the chosen integration itself to make a step ready, not another that serves it', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'all', integrations: [openai] })
		const p = await picker({}, { types: true, filters, connections: [connection('avenvail.ai.anthropic', 'anthropic', { 'ai.chat@1': [] })] })
		expect(ids(p.visible.value)).toContain('avenvail.ai.summarize')
		expect(ids(p.visible.value)).not.toContain('avenvail.core.rename')
		filters.value = { availability: 'ready', integrations: [openai] }
		expect(ids(p.visible.value)).not.toContain('avenvail.ai.summarize')
		filters.value = { availability: 'setup', integrations: [openai] }
		expect(ids(p.visible.value)).toContain('avenvail.ai.summarize')
		filters.value = { availability: 'ready', integrations: [openai, anthropic] }
		expect(ids(p.visible.value)).toContain('avenvail.ai.summarize')
	})

	it('shows a connection as ready only when a chosen integration serves it', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'setup', integrations: [openai] })
		const p = await picker({}, { types: true, filters, connections: [connection('avenvail.ai.anthropic', 'anthropic', { 'ai.chat@1': [] })] })
		const shown = (id: string) => p.visible.value.find(e => e.node.id === id)!.needs.map(n => n.status)
		expect(shown('avenvail.ai.summarize')).toEqual(['missing'])
		filters.value = { availability: 'all', integrations: [anthropic] }
		expect(shown('avenvail.ai.summarize')).toEqual(['ready'])
		filters.value = { availability: 'setup', integrations: [] }
		expect(p.visible.value.find(e => e.node.id === 'avenvail.ai.summarize')).toBeUndefined()
		filters.value = { availability: 'all', integrations: [] }
		expect(shown('avenvail.ai.summarize')).toEqual(['ready'])
		expect(statusOf(p, 'avenvail.ai.summarize')).toEqual(['ready'])
	})

	it('counts an integration by the steps it would show, without the other chosen ones', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'all', integrations: ['avenvail.discord.webhook'] })
		const p = await picker({}, { types: true, filters })
		const options = p.integrations('share-and-notify')
		expect(options.find(i => i.key === 'avenvail.discord.webhook')!.count).toBe(2)
		expect(options.find(i => i.key === 'avenvail.notifications.gotify')!.count).toBe(1)
		filters.value = { availability: 'ready', integrations: ['avenvail.discord.webhook'] }
		const ready = p.integrations('share-and-notify')
		expect(ready.find(i => i.key === 'avenvail.discord.webhook')!.count).toBe(0)
		expect(p.integrations('share-and-notify', 'gotify').find(i => i.key === 'avenvail.notifications.gotify')!.count).toBe(0)
	})

	it('finds steps by an integration name, below steps named for it, in the quick picker too', async () => {
		const p = await picker({}, { types: true })
		const found = ids(p.search('discord'))
		expect(found).toEqual(expect.arrayContaining(['avenvail.core.notify', 'avenvail.core.post-file']))
		expect(found).not.toContain('avenvail.ai.summarize')
		expect(ids(p.search('webhook'))[0]).toBe('avenvail.core.send-webhook')
	})

	it('counts categories, featured steps and search with the filters, before the section limits', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'ready', integrations: [] })
		const p = await picker({ sourceNode: 'avenvail.transcription.transcribe', sourcePort: 'next' }, { types: true, filters, recent: ['avenvail.ai.summarize', 'avenvail.core.rename', 'avenvail.core.notify'] })
		expect(p.categories.value.find(c => c.id === 'share-and-notify')!.count).toBe(p.byCategory('share-and-notify').length)
		expect(p.categories.value.find(c => c.id === 'storage')!.count).toBe(0)
		const { suggested, recent } = p.featured(4)
		expect(ids(suggested)).not.toContain('avenvail.ai.summarize')
		expect(ids(recent)).toEqual(['avenvail.core.rename'])
		expect(ids(p.search('notify'))).not.toContain('avenvail.core.notify')
		expect(p.categoriesFor('rename').find(c => c.id === 'files')!.count).toBe(1)
	})

	it('treats an instance default as ready through the integration it was set up as', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'ready', integrations: [] })
		const instance = [
			{ key: 'media@1', offers: [] },
			{ key: 'transcription@1', offers: [['segments']], services: [{ typeId: 'avenvail.transcription.worker', presetId: 'avenvail-transcription' }] },
		]
		const p = await picker({}, { types: true, filters, instance })
		expect(ids(p.visible.value)).toContain('avenvail.transcription.transcribe')
		filters.value = { availability: 'ready', integrations: ['avenvail.transcription.worker:avenvail-transcription'] }
		expect(ids(p.visible.value)).toEqual(['avenvail.transcription.transcribe'])
		filters.value = { availability: 'ready', integrations: ['avenvail.transcription.openai-compatible:speaches'] }
		expect(ids(p.visible.value)).toEqual([])
	})

	it('leaves steps with unknown connections out of both ready and setup', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'ready', integrations: [] })
		const p = await picker({}, { types: true, filters, connections: 'fail' })
		expect(ids(p.visible.value)).not.toContain('avenvail.ai.summarize')
		filters.value = { availability: 'setup', integrations: [] }
		expect(ids(p.visible.value)).not.toContain('avenvail.ai.summarize')
	})

	it('keeps restricted steps out of ready and setup but in all steps', async () => {
		const filters = ref<NodePickerFilters>({ availability: 'all', integrations: [] })
		const p = await picker({ workflowKind: 'intake' }, { types: true, filters })
		const restricted = p.entries.value.filter(e => e.unavailable).map(e => e.node.id)
		expect(restricted.length).toBeGreaterThan(0)
		expect(ids(p.visible.value)).toEqual(expect.arrayContaining(restricted))
		for (const c of p.categories.value) {
			const list = p.byCategory(c.id)
			const blocked = list.findIndex(e => e.unavailable)
			if (blocked >= 0) expect(list.slice(blocked).every(e => e.unavailable)).toBe(true)
			const usable = list.filter(e => !e.unavailable).map(e => e.name)
			expect(usable).toEqual([...usable].sort(nameCollator('en').compare))
		}
		filters.value = { availability: 'ready', integrations: [] }
		expect(ids(p.visible.value).filter(id => restricted.includes(id))).toEqual([])
		filters.value = { availability: 'setup', integrations: [] }
		expect(ids(p.visible.value).filter(id => restricted.includes(id))).toEqual([])
	})
})

describe('nameCollator', () => {
	it('sorts by locale, ignoring case, with numbers in order', () => {
		expect(['Step 10', 'step 2', 'Écho', 'apple', 'Banana'].sort(nameCollator('en').compare)).toEqual(['apple', 'Banana', 'Écho', 'step 2', 'Step 10'])
	})
})

describe('matchesFilters', () => {
	const need = (status: ConnectionStatus, integrations: string[], readyVia: string[]): PickerNeed => ({ name: '', status, integrations, readyVia })
	const entry = (needs: PickerNeed[], unavailable: Unavailable | null = null) => ({ needs, unavailable }) as PickerEntry
	const ready = (integrations: string[] = []) => ({ availability: 'ready' as const, integrations })
	const setup = (integrations: string[] = []) => ({ availability: 'setup' as const, integrations })

	it('needs every connection ready, and any one option of each', () => {
		const both = entry([need('ready', ['a', 'b'], ['b']), need('missing', ['c'], [])])
		expect(matchesFilters(both, ready())).toBe(false)
		expect(matchesFilters(both, setup())).toBe(true)
		const alternatives = entry([need('ready', ['a', 'b'], ['b']), need('ready', ['c'], ['c'])])
		expect(matchesFilters(alternatives, ready())).toBe(true)
		expect(matchesFilters(alternatives, ready(['a']))).toBe(false)
		expect(matchesFilters(alternatives, ready(['b']))).toBe(true)
		expect(matchesFilters(alternatives, ready(['a', 'c']))).toBe(false)
		expect(matchesFilters(alternatives, ready(['b', 'c']))).toBe(true)
	})

	it('ORs integrations and drops steps that need none when one is chosen', () => {
		const plain = entry([])
		const ai = entry([need('missing', ['a', 'b'], [])])
		expect(matchesFilters(plain, { availability: 'all', integrations: ['a'] })).toBe(false)
		expect(matchesFilters(ai, { availability: 'all', integrations: ['x', 'b'] })).toBe(true)
		expect(matchesFilters(ai, { availability: 'all', integrations: ['x'] })).toBe(false)
		expect(matchesFilters(plain, ready())).toBe(true)
	})

	it('does not count an unknown or restricted step as needing setup', () => {
		expect(matchesFilters(entry([need('unknown', ['a'], [])]), setup())).toBe(false)
		expect(matchesFilters(entry([need('unknown', ['a'], [])]), ready())).toBe(false)
		expect(matchesFilters(entry([need('missing', ['a'], [])], { reason: 'admin-only' }), setup())).toBe(false)
		expect(matchesFilters(entry([], { reason: 'admin-only' }), ready())).toBe(false)
	})
})
