import * as Api from '~/api/generated'

export function useWorkflowNodes() {
	const { value: nodes, loaded, ensure: load } = useSharedCache('workflow-nodes', async () => (await Api.listWorkflowNodes()).data.items as unknown as NodeItem[], (): NodeItem[] => [])
	const { t, te } = useI18n()

	const byType = computed(() => new Map(nodes.value.map(n => [n.type, n])))

	function find(type: string | undefined) {
		return type ? byType.value.get(type) : undefined
	}

	function text(node: NodeItem | undefined, part: string, fallback: string) {
		const key = node ? `automationNodes.${node.id}.${part}` : ''
		return node && te(key, 'en') ? t(key) : fallback
	}

	function nodeName(node: NodeItem | undefined, fallback = '') {
		return text(node, 'name', node?.name ?? fallback)
	}

	function nodeDescription(node: NodeItem | undefined) {
		return text(node, 'description', node?.description ?? '')
	}

	function nodeDetails(node: NodeItem | undefined) {
		return text(node, 'details', node?.details ?? '')
	}

	function nodeKeywords(node: NodeItem | undefined) {
		return text(node, 'keywords', '')
	}

	function settingTitle(node: NodeItem | undefined, path: string[], schema: SettingSchema) {
		return text(node, `settings.${path.join('.')}.title`, schema.title ?? path.at(-1) ?? '')
	}

	function settingDescription(node: NodeItem | undefined, path: string[], schema: SettingSchema) {
		return text(node, `settings.${path.join('.')}.description`, schema.description ?? '')
	}

	function enumLabel(node: NodeItem | undefined, path: string[], value: string) {
		return text(node, `settings.${path.join('.')}.values.${value}`, value)
	}

	function settingPlaceholder(node: NodeItem | undefined, path: string[], fallback: string, settings: Record<string, unknown>) {
		const schema = path.length === 1 ? node?.settings.properties?.[path[0]!] : undefined
		const when = schema?.['x-placeholder-when']?.find(w => JSON.stringify(settings[w.setting] ?? null) === JSON.stringify(w.equals ?? null))
		const key = when ? `placeholderWhen.${when.setting}.${String(when.equals)}` : 'placeholder'
		return text(node, `settings.${path.join('.')}.${key}`, fallback)
	}

	function choiceLabel(node: NodeItem | undefined, path: string[], choice: { value: unknown, label: string }) {
		return text(node, `settings.${path.join('.')}.choices.${String(choice.value)}.label`, choice.label)
	}

	function choiceHelp(node: NodeItem | undefined, path: string[], choice: { value: unknown, help?: string | null }) {
		return text(node, `settings.${path.join('.')}.choices.${String(choice.value)}.help`, choice.help ?? '') || undefined
	}

	function groupLabel(node: NodeItem | undefined, group: SettingGroup) {
		return text(node, `groups.${group.id}.label`, group.label)
	}

	function groupHelp(node: NodeItem | undefined, group: SettingGroup) {
		return text(node, `groups.${group.id}.help`, group.help ?? '')
	}

	function groupEmpty(node: NodeItem | undefined, group: SettingGroup) {
		return text(node, `groups.${group.id}.empty`, group.emptySummary ?? '')
	}

	function outputLabel(node: NodeItem | undefined, output: NodeOutput) {
		return text(node, `outputs.${output.name}.label`, output.label ?? '')
	}

	function outputDescription(node: NodeItem | undefined, output: NodeOutput) {
		return text(node, `outputs.${output.name}.description`, output.description ?? '')
	}

	function settingText(node: NodeItem | undefined, path: string[], part: string, fallback: string) {
		return text(node, `settings.${path.join('.')}.${part}`, fallback)
	}

	function stepLabel(step: StepDefinition | undefined, node?: NodeItem) {
		if (!step) return ''
		return step.name || nodeName(node ?? find(step.type), step.id)
	}

	return { nodes, loaded, load, find, byType, nodeName, nodeDescription, nodeDetails, nodeKeywords, settingTitle, settingDescription, settingPlaceholder, enumLabel, choiceLabel, choiceHelp, groupLabel, groupHelp, groupEmpty, outputLabel, outputDescription, settingText, stepLabel }
}
