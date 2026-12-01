export function useWorkflowNodes() {
  const nodes = useState<NodeItem[]>('workflow-nodes', () => [])
  const loaded = useState('workflow-nodes-loaded', () => false)
  const { t, te } = useI18n()

  async function load() {
    if (loaded.value) return
    nodes.value = (await api<{ items: NodeItem[] }>('/api/v1/workflow-nodes')).items
    loaded.value = true
  }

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

  function guide(node: NodeItem | undefined): NodeGuide | undefined {
    if (!node?.guide) return undefined
    const g = node.guide
    return { does: text(node, 'guide.does', g.does), reads: text(node, 'guide.reads', g.reads), returns: text(node, 'guide.returns', g.returns) }
  }

  function stepLabel(step: StepDefinition | undefined, node?: NodeItem) {
    if (!step) return ''
    return step.name || nodeName(node ?? find(step.type), step.id)
  }

  return { nodes, loaded, load, find, byType, nodeName, nodeDescription, nodeKeywords, settingTitle, settingDescription, settingPlaceholder, enumLabel, choiceLabel, choiceHelp, groupLabel, groupHelp, groupEmpty, outputLabel, outputDescription, guide, stepLabel }
}
