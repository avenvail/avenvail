import { afterEach, describe, expect, it, vi } from 'vitest'
import { withSetup } from './helpers'

function node(id: string, patch: Partial<NodeItem> = {}): NodeItem {
	return { type: `${id}@1`, id, ports: ['next'], outputs: [], settings: { type: 'object', properties: {} }, ...patch } as unknown as NodeItem
}

const nodes = new Map([node('avenvail.core.rename'), node('avenvail.core.tag'), node('avenvail.core.manual')].map(n => [n.type, n]))

const cleanups: (() => void)[] = []

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

async function setup(patch: Partial<Parameters<typeof useWorkflowEditing>[0]> = {}, kind = 'library') {
	const definition = ref<WorkflowDefinition | null>({
		schemaVersion: 1,
		kind,
		trigger: { type: 'avenvail.core.manual@1' },
		steps: [
			{ id: 'a', type: 'avenvail.core.rename@1', settings: {} },
			{ id: 'b', type: 'avenvail.core.tag@1', settings: {} },
		],
		edges: [{ from: 'trigger', to: 'a' }, { from: 'a', to: 'b' }],
	} as WorkflowDefinition)
	const layout = ref<WorkflowLayout>({ positions: { trigger: { x: 0, y: 0 }, a: { x: 340, y: 0 }, b: { x: 680, y: 0 } } })
	const graph = computed(() => new WorkflowGraph(definition.value!))
	const selected = ref<string | null>(null)
	const selectedEdge = ref<number | null>(null)
	const changed = vi.fn()
	const moved = vi.fn()
	const reveal = vi.fn()
	const focusStep = vi.fn()
	const { result, unmount } = await withSetup(() => useWorkflowEditing({
		definition,
		layout,
		graph,
		portsOf: () => ['next'],
		outputsOf: () => [],
		findNode: type => type ? nodes.get(type) : undefined,
		fields: () => [],
		selected,
		selectedEdge,
		changed,
		moved,
		reveal,
		focusStep,
		...patch,
	}))
	cleanups.push(unmount)
	return { editing: result, definition, layout, selected, selectedEdge, changed, moved, reveal, focusStep }
}

describe('useWorkflowEditing', () => {
	it('refuses a connection that would make a loop', async () => {
		const { editing, definition, changed } = await setup()
		editing.connect({ from: 'b', to: 'a' })
		expect(definition.value!.edges).toHaveLength(2)
		expect(changed).not.toHaveBeenCalled()
	})

	it('adds a connection once', async () => {
		const { editing, definition, changed } = await setup()
		editing.connect({ from: 'trigger', to: 'b' })
		editing.connect({ from: 'trigger', to: 'b' })
		expect(definition.value!.edges.filter(e => e.from === 'trigger' && e.to === 'b')).toHaveLength(1)
		expect(changed).toHaveBeenCalledTimes(1)
	})

	it('removes a step with its connections and position', async () => {
		const { editing, definition, layout, selected } = await setup()
		selected.value = 'a'
		editing.removeSelection()
		expect(definition.value!.steps.map(s => s.id)).toEqual(['b'])
		expect(definition.value!.edges).toEqual([])
		expect(layout.value.positions).not.toHaveProperty('a')
		expect(selected.value).toBeNull()
	})

	it('removes the selected connection before the selected step, and never the trigger', async () => {
		const { editing, definition, selected, selectedEdge } = await setup()
		selected.value = 'a'
		selectedEdge.value = 1
		editing.removeSelection()
		expect(definition.value!.edges).toEqual([{ from: 'trigger', to: 'a' }])
		expect(definition.value!.steps).toHaveLength(2)

		selected.value = triggerId
		editing.removeSelection()
		expect(definition.value!.steps).toHaveLength(2)
	})

	it('inserts a step into a connection and shifts the steps after it', async () => {
		const { editing, definition, layout, selected, reveal, focusStep } = await setup()
		editing.openInsert(1)
		editing.pick(nodes.get('avenvail.core.rename@1')!)

		const added = definition.value!.steps.at(-1)!.id
		expect(added).toBe('rename')
		expect(definition.value!.edges).toEqual([{ from: 'trigger', to: 'a' }, { from: 'a', to: added }, { from: added, to: 'b' }])
		expect(layout.value.positions![added]).toEqual({ x: 680, y: 0 })
		expect(layout.value.positions!.b).toEqual({ x: 1020, y: 0 })
		expect(selected.value).toBe(added)
		expect(reveal).toHaveBeenCalledWith(added)
		expect(focusStep).toHaveBeenCalledWith(added)
		expect(editing.pickerOpen.value).toBe(false)
	})

	it('gives a step that checks a file or content the upload in an intake workflow', async () => {
		const check = node('avenvail.core.already-in-library', {
			settings: { type: 'object', properties: { target: { 'x-type': 'file', 'x-bindable': true }, content: { 'x-type': 'content', 'x-bindable': true } } },
		} as Partial<NodeItem>)
		const outputsOf = (id: string) => id === 'trigger' ? [{ name: 'content', type: 'content' }] as NodeOutput[] : []
		const intake = await setup({ outputsOf }, 'intake')
		intake.editing.openPicker('a')
		intake.editing.pick(check)
		expect(intake.definition.value!.steps.at(-1)!.settings).toEqual({ content: { ref: 'trigger.content' } })

		const library = await setup({ outputsOf })
		library.editing.openPicker('a')
		library.editing.pick(check)
		expect(library.definition.value!.steps.at(-1)!.settings).toEqual({})
	})

	it('gives steps after an email a saved file, or the original email until one is saved', async () => {
		const save = node('avenvail.core.save-file', { settings: { type: 'object', required: ['content'], properties: { content: { 'x-type': 'content', 'x-bindable': true } } } as unknown as ObjectSchema })
		const copy = node('avenvail.webdav.copy', { settings: { type: 'object', properties: { target: { 'x-type': 'file', 'x-bindable': true }, content: { 'x-type': 'content', 'x-bindable': true } } } as unknown as ObjectSchema })
		const tag = node('avenvail.core.tag', { settings: { type: 'object', properties: { target: { 'x-type': 'file', 'x-bindable': true } } } as unknown as ObjectSchema })
		const outputs: Record<string, NodeOutput[]> = {
			'trigger': [{ name: 'text', type: 'string' }, { name: 'message', type: 'content' }] as NodeOutput[],
			'save-file': [{ name: 'file', type: 'file' }] as NodeOutput[],
		}
		const { editing, definition } = await setup({ outputsOf: id => outputs[id] ?? [] })
		definition.value = { ...definition.value!, trigger: { type: 'avenvail.core.email-received@1' }, steps: [], edges: [] }
		const add = (from: string, picked: NodeItem) => {
			editing.openPicker(from)
			editing.pick(picked)
			return definition.value!.steps.at(-1)!
		}
		expect(add('trigger', copy).settings).toEqual({ content: { ref: 'trigger.message' } })
		expect(add('trigger', tag).settings).toEqual({})
		const saved = add('trigger', save)
		expect(saved.settings).toEqual({ content: { ref: 'trigger.message' } })
		expect(add(saved.id, tag).settings).toEqual({ target: { ref: 'steps.save-file.file' } })
		expect(add(saved.id, copy).settings).toEqual({ target: { ref: 'steps.save-file.file' } })
	})

	it('leaves settings picked from a connection\'s list or a date picker for their editors', async () => {
		const calendar = node('avenvail.homeassistant.calendar-event', {
			settings: {
				type: 'object',
				required: ['calendar', 'title', 'starts'],
				properties: {
					calendar: { 'x-type': 'string', 'x-bindable': true, 'x-connection-options': { list: 'calendars', connection: 'connection' } },
					title: { 'x-type': 'string', 'x-bindable': true },
					starts: { 'x-type': 'string', 'x-bindable': true, 'x-editor': 'date-or-time' },
				},
			},
		} as Partial<NodeItem>)
		const { editing, definition } = await setup({ outputsOf: id => id === 'trigger' ? [{ name: 'name', type: 'string' }] as NodeOutput[] : [] })
		editing.openPicker('a')
		editing.pick(calendar)
		expect(definition.value!.steps.at(-1)!.settings).toEqual({ title: { ref: 'trigger.name' } })
	})

	it('lets an inserted content step take over only the reads that accept its format', async () => {
		const content = (accepts?: string[]) => ({ 'x-type': 'content', 'x-bindable': true, ...(accepts ? { 'x-accepts': accepts } : {}) })
		const reader = (id: string, accepts?: string[]) => node(id, { settings: { type: 'object', properties: { content: content(accepts) } } } as Partial<NodeItem>)
		const inserted = (id: string, format: string | null) => node(id, {
			outputs: [{ name: 'content', type: 'content', format }],
			settings: { type: 'object', properties: { content: content(format ? [format] : undefined) }, required: ['content'] },
		} as unknown as Partial<NodeItem>)
		const strip = inserted('avenvail.images.strip-metadata', 'image')
		const zip = inserted('example.zip', null)
		const catalog = new Map([reader('avenvail.core.load-content'), reader('avenvail.documents.read-text', ['document']), reader('avenvail.images.resize', ['image']), strip, zip].map(n => [n.type, n]))

		async function insert(readerType: string, step: NodeItem) {
			const ctx = await setup({
				findNode: type => type ? catalog.get(type) : undefined,
				outputsOf: id => (id === 'a' ? [{ name: 'content', type: 'content', format: null }] : catalog.get(ctx.definition.value!.steps.find(s => s.id === id)?.type ?? '')?.outputs ?? []) as NodeOutput[],
			})
			const d = ctx.definition.value!
			d.steps = [{ id: 'a', type: 'avenvail.core.load-content@1', settings: {} }, { id: 'b', type: `${readerType}@1`, settings: { content: { ref: 'steps.a.content' } } }]
			ctx.editing.openInsert(1)
			ctx.editing.pick(step)
			return { added: d.steps.at(-1)!, read: d.steps.find(s => s.id === 'b')!.settings.content }
		}

		const image = await insert('avenvail.documents.read-text', strip)
		expect(image.added.settings.content).toEqual({ ref: 'steps.a.content' })
		expect(image.read).toEqual({ ref: 'steps.a.content' })

		const fits = await insert('avenvail.images.resize', strip)
		expect(fits.read).toEqual({ ref: `steps.${fits.added.id}.content` })

		const unknown = await insert('avenvail.documents.read-text', zip)
		expect(unknown.read).toEqual({ ref: `steps.${unknown.added.id}.content` })
	})

	it('duplicates a step with its incoming connections below the original', async () => {
		const { editing, definition, layout, selected } = await setup()
		editing.duplicateStep('b')
		expect(definition.value!.steps.map(s => s.id)).toEqual(['a', 'b', 'tag'])
		expect(definition.value!.edges).toContainEqual({ from: 'a', to: 'tag' })
		expect(layout.value.positions!.tag).toEqual({ x: 680, y: 96 })
		expect(selected.value).toBe('tag')
	})

	it('records a move as a layout change', async () => {
		const { editing, layout, moved, changed } = await setup()
		editing.moveStep('a', { x: 10.4, y: 20.6 })
		expect(layout.value.positions!.a).toEqual({ x: 10, y: 21 })
		expect(moved).toHaveBeenCalledTimes(1)
		expect(changed).not.toHaveBeenCalled()
	})

	it('clears a step name that is only spaces', async () => {
		const { editing, definition } = await setup()
		editing.rename('a', '  Tidy  ')
		expect(definition.value!.steps[0]!.name).toBe('Tidy')
		editing.rename('a', '   ')
		expect(definition.value!.steps[0]).not.toHaveProperty('name')
	})
})
