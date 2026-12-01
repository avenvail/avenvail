export type AiFeatureSource = 'provider' | 'inferred' | 'tested' | 'user' | 'unknown' | 'connection'

export interface AiFeatureState {
  supported: boolean | null
  source: AiFeatureSource
  checkedAt: string | null
}

export interface AiModelItem {
  id: string
  name: string | null
  listed: boolean
  contextTokens: number | null
  maxOutputTokens: number | null
  features: Record<string, AiFeatureState>
}

export interface AiCatalog {
  defaultModel: string | null
  canList: boolean
  fetchedAt: string | null
  error: string | null
  errorAt: string | null
  stale: boolean
  connectionFeatures: string[]
  models: AiModelItem[]
}

export interface AiCheck {
  feature: string
  supported: boolean | null
  message: string | null
}

export interface AiInheritingWorkflow {
  workflowId: string
  name: string
  published: boolean
  steps: string[]
}

export const aiModelFeatures = ['images', 'structured-output', 'json-mode', 'temperature'] as const

/** The model catalog of one AI connection, shared by every picker that shows it. */
export function useAiModels(connectionId: MaybeRefOrGetter<string | undefined>) {
  const catalogs = useState<Record<string, AiCatalog>>('ai-catalogs', () => ({}))
  const loading = ref(false)
  const error = ref<string | null>(null)

  const catalog = computed(() => {
    const id = toValue(connectionId)
    return id ? catalogs.value[id] : undefined
  })

  function store(id: string, value: AiCatalog) {
    catalogs.value = { ...catalogs.value, [id]: value }
    return value
  }

  async function run(path: string, init?: Parameters<typeof api>[1]) {
    const id = toValue(connectionId)
    if (!id) return
    loading.value = true
    error.value = null
    try {
      return store(id, await api<AiCatalog>(`/api/v1/connections/${id}/models${path}`, init))
    }
    catch (e) {
      error.value = problemMessage(e)
      throw e
    }
    finally {
      loading.value = false
    }
  }

  const load = () => run('')
  const refresh = () => run('/refresh', { method: 'POST' })
  const setFeatures = (model: string, features: Record<string, boolean | null>) =>
    run('/features', { method: 'PUT', body: { model, features } })

  async function check(model: string) {
    const id = toValue(connectionId)
    if (!id) return []
    loading.value = true
    try {
      const result = await api<{ checks: AiCheck[], catalog: AiCatalog }>(`/api/v1/connections/${id}/models/check`, { method: 'POST', body: { model } })
      store(id, result.catalog)
      return result.checks
    }
    finally {
      loading.value = false
    }
  }

  watch(() => toValue(connectionId), (id) => {
    if (id && !catalogs.value[id]) load().catch(() => {})
  }, { immediate: true })

  return { catalog, loading, error, load, refresh, setFeatures, check }
}

export async function inheritingWorkflows(connectionId: string) {
  return (await api<{ items: AiInheritingWorkflow[] }>(`/api/v1/connections/${connectionId}/inheriting`)).items
}
