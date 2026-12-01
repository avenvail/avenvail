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

  function stepLabel(step: StepDefinition | undefined, node?: NodeItem) {
    if (!step) return ''
    return step.name || nodeName(node ?? find(step.type), step.id)
  }

  return { nodes, loaded, load, find, byType, nodeName, nodeDescription, nodeKeywords, settingTitle, settingDescription, enumLabel, stepLabel }
}
