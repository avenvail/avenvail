type NodeCatalogue = Pick<ReturnType<typeof useWorkflowNodes>, 'find' | 'stepLabel'>

interface WorkflowGraphOptions {
	definition: Ref<WorkflowDefinition | null>
	shapes: Readonly<Ref<Map<string, StepShape>>>
	catalogue: NodeCatalogue
}

/** The draft's graph and what each step's node, ports and outputs are. */
export function useWorkflowGraph(o: WorkflowGraphOptions) {
	const { t } = useI18n()

	const graph = computed(() => new WorkflowGraph(o.definition.value ?? { schemaVersion: 1, kind: 'library', trigger: { type: '' }, steps: [], edges: [] }))

	function nodeOf(stepId: string) {
		return o.catalogue.find(graph.value.step(stepId)?.type)
	}

	function portsOf(stepId: string): string[] {
		const shape = o.shapes.value.get(stepId)
		const step = graph.value.step(stepId)
		const declared = shape ? shape.ports.filter(p => p !== errorPort) : nodeOf(stepId)?.ports ?? ['next']
		return step?.onError === 'route' ? [...declared, errorPort] : declared
	}

	function outputsOf(stepId: string): NodeOutput[] {
		return o.shapes.value.get(stepId)?.outputs ?? nodeOf(stepId)?.outputs ?? []
	}

	function sourceIcon(source: string) {
		return nodeOf(source)?.icon
	}

	function sourceLabel(source: string) {
		if (source === 'subject') return t('automations.values.subject')
		if (source === triggerId) return t('automations.trigger')
		if (source === 'run') return t('automations.values.run')
		if (source === 'owner') return t('automations.values.owner')
		return o.catalogue.stepLabel(graph.value.step(source))
	}

	return { graph, nodeOf, portsOf, outputsOf, sourceIcon, sourceLabel }
}
