type Point = { x: number, y: number }
type PickerContext = { kind: 'step' | 'trigger', from: string | null, port: string, insert?: number, at?: Point, anchor?: Point }

interface WorkflowEditingOptions {
	definition: Ref<WorkflowDefinition | null>
	layout: Ref<WorkflowLayout>
	graph: Readonly<Ref<WorkflowGraph>>
	portsOf: (stepId: string) => string[]
	outputsOf: (stepId: string) => NodeOutput[]
	findNode: (type: string | undefined) => NodeItem | undefined
	fields: () => FieldDefinition[]
	selected: Ref<string | null>
	selectedEdge: Ref<number | null>
	/** Records an edit to the definition and schedules a save. */
	changed: () => void
	/** Records a layout-only change and schedules a save. */
	moved: () => void
	/** Scrolls the canvas to a step that was just added. */
	reveal: (stepId: string) => void
	/** Moves keyboard focus to the inspector of a step that was just added. */
	focusStep: (stepId: string) => void
}

const nodeGap = { x: 340, y: 96 }

/** Adding, connecting, moving and removing steps in the draft, with the step picker that adds them. */
export function useWorkflowEditing(o: WorkflowEditingOptions) {
	const toast = useToast()
	const { t } = useI18n()

	function positionOf(stepId: string): Point {
		return o.layout.value.positions?.[stepId] ?? layoutGraph(o.graph.value).get(stepId) ?? { x: 0, y: 0 }
	}

	function freeSpot(start: Point, except?: string): Point {
		const taken = o.graph.value.ids.filter(id => id !== except).map(positionOf)
		const spot = { ...start }
		while (taken.some(p => Math.abs(p.x - spot.x) < 240 && Math.abs(p.y - spot.y) < 72)) spot.y += nodeGap.y
		return spot
	}

	function place(stepId: string, at: Point) {
		const positions = { ...o.layout.value.positions }
		for (const id of o.graph.value.ids) positions[id] ??= positionOf(id)
		positions[stepId] = { x: Math.round(at.x), y: Math.round(at.y) }
		o.layout.value = { ...o.layout.value, positions }
	}

	function shiftRight(from: string, except: string) {
		const edges = o.definition.value?.edges ?? []
		const moving = new Set([from])
		const queue = [from]
		while (queue.length) {
			const id = queue.shift()!
			for (const e of edges) {
				if (e.from === id && e.to !== except && !moving.has(e.to)) {
					moving.add(e.to)
					queue.push(e.to)
				}
			}
		}
		const positions = { ...o.layout.value.positions }
		for (const id of moving) {
			const at = positionOf(id)
			positions[id] = { x: at.x + nodeGap.x, y: at.y }
		}
		o.layout.value = { ...o.layout.value, positions }
	}

	function moveStep(stepId: string, at: Point) {
		place(stepId, at)
		o.moved()
	}

	function arrange() {
		o.layout.value = { ...o.layout.value, positions: Object.fromEntries(layoutGraph(o.graph.value)) }
		o.moved()
	}

	const picker = ref<PickerContext | null>(null)
	const pickerOpen = computed({
		get: () => !!picker.value,
		set: (v) => { if (!v) picker.value = null },
	})

	function openPicker(from: string | null, port = 'next', at?: Point, anchor?: Point) {
		picker.value = { kind: 'step', from, port, at, anchor }
	}

	function openInsert(index: number, anchor?: Point) {
		const edge = o.definition.value?.edges[index]
		if (!edge) return
		picker.value = { kind: 'step', from: edge.from, port: edge.port ?? 'next', insert: index, anchor }
	}

	function openAdd(at?: Point) {
		const ordered = o.graph.value.ordered()
		const from = o.selected.value ?? ordered.at(-1) ?? triggerId
		const ports = o.portsOf(from).filter(p => p !== errorPort)
		if (ports.length === 1) openPicker(from, ports[0]!, at)
		else picker.value = { kind: 'step', from: null, port: 'next', at: at ?? freeSpot({ x: positionOf(from).x + nodeGap.x, y: positionOf(from).y }) }
	}

	function changeTrigger() {
		picker.value = { kind: 'trigger', from: null, port: 'next' }
	}

	const suggested = ref(new Map<string, Set<string>>())

	/**
	 * Fills required settings with the closest matching value, except ones picked from a connection's list or a date picker. In an intake workflow, a step that reads the run's file
	 * unless given content also gets content, since the upload isn't a saved file yet. Runs an email starts have no file, so there a step's file
	 * comes from an earlier step, or the step gets content when none saved one.
	 */
	function suggest(stepId: string, node: NodeItem, settings: Record<string, unknown>) {
		const choices = valuesFor(o.graph.value, stepId, o.outputsOf, o.fields())
		const paths = new Set<string>()
		const properties = Object.entries(node.settings.properties ?? {})
		const fileless = !!o.definition.value && startsFromEmail(o.definition.value)
		const needsFile = fileless && properties.some(([key, s]) => key === 'target' && s['x-type'] === 'file')
		const savedFile = needsFile ? suggestValue(choices, 'file') : null
		const readsUpload = o.definition.value?.kind === 'intake' && properties.some(([, s]) => s['x-type'] === 'file')
		for (const [key, schema] of properties) {
			const wanted = node.settings.required?.includes(key) || (readsUpload && schema['x-type'] === 'content')
				|| (needsFile && (savedFile ? key === 'target' : schema['x-type'] === 'content'))
			if (!wanted || settings[key] !== undefined) continue
			if (schema['x-type'] === 'list' && !scalarItem(schema)) settings[key] = [{}]
			if (!schema['x-bindable'] || schema['x-connection-options'] || schema['x-editor'] === 'date-or-time') continue
			const path = suggestValue(choices, schema['x-type'], schema['x-accepts'])
			if (path) {
				settings[key] = { ref: path }
				paths.add(`/${key}`)
			}
		}
		if (paths.size) suggested.value.set(stepId, paths)
	}

	/**
	 * An inserted content step takes over its successor's content reads, so the successor sees the changed content.
	 * A read whose setting doesn't accept the new content's format keeps its binding.
	 */
	function rewire(step: StepDefinition, node: NodeItem, nextId: string) {
		const output = o.outputsOf(step.id).find(out => out.type === 'content')
		const input = Object.entries(node.settings.properties ?? {}).find(([, s]) => s['x-type'] === 'content')?.[0]
		const read = input ? step.settings[input] : undefined
		const next = o.graph.value.step(nextId)
		const nextNode = next && o.findNode(next.type)
		if (!output || !isRefBinding(read) || !next || !nextNode) return
		for (const [key, schema] of Object.entries(nextNode.settings.properties ?? {})) {
			const value = next.settings[key]
			if (schema['x-type'] === 'content' && isRefBinding(value) && value.ref === read.ref && choiceFits('content', schema['x-accepts'], output)) {
				next.settings[key] = { ref: `steps.${step.id}.${output.name}` }
			}
		}
	}

	function pick(node: NodeItem) {
		const d = o.definition.value
		const context = picker.value
		if (!d || !context) return
		picker.value = null
		if (context.kind === 'trigger') {
			d.trigger = { type: node.type, settings: {} }
			o.selected.value = triggerId
			o.changed()
			o.focusStep(triggerId)
			return
		}
		const stepId = newStepId(d, node.id)
		const step: StepDefinition = { id: stepId, type: node.type, settings: structuredClone(toRaw(node.initialSettings ?? {})) }
		const replaced = context.insert !== undefined ? d.edges[context.insert] : undefined
		d.steps.push(step)
		if (context.from) d.edges.push(context.port === 'next' ? { from: context.from, to: stepId } : { from: context.from, port: context.port, to: stepId })
		if (replaced) {
			d.edges.splice(context.insert!, 1)
			const out = node.ports.filter(p => p !== errorPort)
			if (out.length === 1 && out[0] === 'next') d.edges.push({ from: stepId, to: replaced.to })
		}
		const source = context.from ? positionOf(context.from) : null
		if (replaced) {
			const target = positionOf(replaced.to)
			shiftRight(replaced.to, stepId)
			place(stepId, target)
		}
		else {
			const index = context.from ? Math.max(0, o.portsOf(context.from).indexOf(context.port)) : 0
			const others = o.graph.value.ids.filter(id => id !== stepId)
			place(stepId, context.at ?? freeSpot(source ? { x: source.x + nodeGap.x, y: source.y + index * nodeGap.y } : { x: Math.max(0, ...others.map(id => positionOf(id).x)) + nodeGap.x, y: 0 }, stepId))
		}
		suggest(stepId, node, d.steps.at(-1)!.settings)
		if (replaced) rewire(d.steps.at(-1)!, node, replaced.to)
		o.reveal(stepId)
		o.selected.value = stepId
		o.selectedEdge.value = null
		o.changed()
		o.focusStep(stepId)
	}

	function connect(edge: EdgeDefinition) {
		const d = o.definition.value
		if (!d) return
		const port = edge.port ?? 'next'
		if (o.graph.value.wouldCycle(edge.from, edge.to)) {
			toast.add({ title: t('automations.cycle'), color: 'warning', icon: 'i-lucide-triangle-alert' })
			return
		}
		if (d.edges.some(e => e.from === edge.from && (e.port ?? 'next') === port && e.to === edge.to)) return
		d.edges.push(port === 'next' ? { from: edge.from, to: edge.to } : { from: edge.from, port, to: edge.to })
		o.changed()
	}

	function disconnect(index: number) {
		o.definition.value?.edges.splice(index, 1)
		o.selectedEdge.value = null
		o.changed()
	}

	function removeStep(stepId: string) {
		const d = o.definition.value
		if (!d || stepId === triggerId) return
		d.steps = d.steps.filter(s => s.id !== stepId)
		d.edges = d.edges.filter(e => e.from !== stepId && e.to !== stepId)
		if (o.layout.value.positions?.[stepId]) {
			const { [stepId]: _, ...positions } = o.layout.value.positions
			o.layout.value = { ...o.layout.value, positions }
		}
		suggested.value.delete(stepId)
		o.selected.value = null
		o.changed()
	}

	function duplicateStep(stepId: string) {
		const d = o.definition.value
		const step = d?.steps.find(s => s.id === stepId)
		if (!d || !step) return
		const node = o.findNode(step.type)
		const copyId = newStepId(d, node?.id ?? step.id)
		const at = positionOf(stepId)
		d.steps.push({ ...structuredClone(toRaw(step)), id: copyId })
		for (const edge of d.edges.filter(e => e.to === stepId)) d.edges.push({ ...edge, to: copyId })
		place(copyId, freeSpot({ x: at.x, y: at.y + nodeGap.y }, copyId))
		o.reveal(copyId)
		o.selected.value = copyId
		o.changed()
	}

	function rename(stepId: string, name: string) {
		const step = o.definition.value?.steps.find(s => s.id === stepId)
		if (!step) return
		if (name.trim()) step.name = name.trim()
		else delete step.name
		o.changed()
	}

	/** Deletes the selected connection, or else the selected step. */
	function removeSelection() {
		if (o.selectedEdge.value !== null) disconnect(o.selectedEdge.value)
		else if (o.selected.value && o.selected.value !== triggerId) removeStep(o.selected.value)
	}

	function suggestedFor(stepId: string) {
		return suggested.value.get(stepId) ?? new Set<string>()
	}

	function unsuggest(stepId: string, path: string) {
		suggested.value.get(stepId)?.delete(path)
	}

	function clearSuggestions() {
		suggested.value.clear()
	}

	return {
		picker: computed(() => picker.value),
		pickerOpen,
		openPicker,
		openInsert,
		openAdd,
		changeTrigger,
		pick,
		moveStep,
		arrange,
		connect,
		disconnect,
		removeStep,
		duplicateStep,
		rename,
		removeSelection,
		suggestedFor,
		unsuggest,
		clearSuggestions,
	}
}
