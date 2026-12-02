export type AiSupport = 'supported' | 'unsupported' | 'unknown'

export interface AiRequirement {
  key: 'images' | 'structured'
  features: string[]
  path: string
}

export interface AiStepNeeds {
  kind: AiModelKind
  connectionKey: string
  modelKey: string
  connectionId: string | undefined
  model: string | undefined
  requirements: AiRequirement[]
}

function present(value: unknown) {
  return value !== undefined && value !== null && value !== ''
}

/** What an AI step asks of its model, read from the settings schema so community nodes get it too. */
export function aiStepNeeds(node: NodeItem | undefined, settings: Record<string, unknown>): AiStepNeeds | undefined {
  const properties = Object.entries(node?.settings.properties ?? {})
  const modelKey = properties.find(([, s]) => s['x-editor'] === 'ai-model')?.[0]
  const connection = properties.find(([, s]) => s['x-type'] === 'connection' && capabilityOptions(s).some(o => aiCapabilities.includes(o.capability)))
  if (!modelKey || !connection) return undefined
  const [connectionKey, connectionSchema] = connection
  const kind = kindOf(capabilityFor(connectionSchema, settings, node?.settings.properties)?.capability)
  const requirements: AiRequirement[] = []
  for (const [key, schema] of properties) {
    if (schema['x-editor'] === 'ai-image' && present(settings[key])) requirements.push({ key: 'images', features: ['images'], path: `/${key}` })
  }
  if (kind === 'language' && settings.requireStructuredOutput === true) requirements.push({ key: 'structured', features: ['structured-output', 'json-mode'], path: '/requireStructuredOutput' })
  const model = settings[modelKey]
  return {
    kind,
    connectionKey,
    modelKey,
    connectionId: (settings[connectionKey] as { id?: string } | undefined)?.id,
    model: typeof model === 'string' && model ? model : undefined,
    requirements,
  }
}

const aiCapabilities = ['ai.chat', 'ai.decide', 'ai.extract']

function kindOf(capability: string | undefined): AiModelKind {
  return capability === 'ai.decide' ? 'decision' : capability === 'ai.extract' ? 'extraction' : 'language'
}

export function effectiveModel(needs: AiStepNeeds, catalog: AiCatalog | undefined) {
  const fallback = needs.kind === 'decision' ? catalog?.defaultDecisionModel : needs.kind === 'extraction' ? catalog?.defaultExtractionModel : catalog?.defaultModel
  return needs.model ?? fallback ?? undefined
}

export function modelSupport(catalog: AiCatalog | undefined, model: string | undefined, features: string[]): AiSupport {
  const item = model ? catalog?.models.find(m => m.id === model) : undefined
  const states = features.map(f => item?.features[f]?.supported ?? null)
  if (states.some(s => s === true)) return 'supported'
  if (item && states.length && states.every(s => s === false)) return 'unsupported'
  return 'unknown'
}

/** The effective model of one AI step and the features it lacks, read from the cached catalog. */
export function useAiStepModel(node: () => NodeItem | undefined, settings: () => Record<string, unknown>) {
  const needs = computed(() => aiStepNeeds(node(), settings()))
  const { catalog } = useAiModels(() => needs.value?.connectionId)
  const effective = computed(() => needs.value ? effectiveModel(needs.value, catalog.value) : undefined)
  const inherited = computed(() => !!needs.value && !needs.value.model)
  const problems = computed(() => {
    if (!needs.value || !effective.value || !catalog.value) return []
    return needs.value.requirements
      .map(r => ({ key: r.key, path: r.path, support: modelSupport(catalog.value, effective.value, r.features) }))
      .filter(p => p.support !== 'supported')
  })
  return { needs, catalog, effective, inherited, problems }
}

/** Model problems of every AI step, from the cached model catalogs. Unsupported blocks testing and publishing; unknown only warns. */
export function useAiModelIssues(steps: () => { id: string, node: NodeItem | undefined, settings: Record<string, unknown> }[]) {
  const { t } = useI18n()
  const catalogs = useState<Record<string, AiCatalog>>('ai-catalogs', () => ({}))
  const requested = new Set<string>()

  function ensure(id: string) {
    if (catalogs.value[id] || requested.has(id)) return
    requested.add(id)
    api<AiCatalog>(`/api/v1/connections/${id}/models`)
      .then((catalog) => { catalogs.value = { ...catalogs.value, [id]: catalog } })
      .catch(() => {})
  }

  return computed<ValidationIssue[]>(() => {
    const issues: ValidationIssue[] = []
    for (const step of steps()) {
      const needs = aiStepNeeds(step.node, step.settings)
      if (!needs?.connectionId) continue
      ensure(needs.connectionId)
      const catalog = catalogs.value[needs.connectionId]
      if (!catalog) continue
      const model = effectiveModel(needs, catalog)
      if (!model) {
        issues.push({ severity: 'error', code: 'model_missing', stepId: step.id, path: `/${needs.modelKey}`, message: t('automations.ai.check.noModel') })
        continue
      }
      for (const need of needs.requirements) {
        const support = modelSupport(catalog, model, need.features)
        if (support === 'supported') continue
        const feature = t(`automations.ai.check.needs.${need.key}`)
        issues.push(support === 'unsupported'
          ? { severity: 'error', code: 'model_feature_unsupported', stepId: step.id, path: need.path, message: t('automations.ai.check.unsupported', { model, feature }) }
          : { severity: 'warning', code: 'model_feature_unknown', stepId: step.id, path: need.path, message: t('automations.ai.check.unknown', { model, feature }) })
      }
    }
    return issues
  })
}
