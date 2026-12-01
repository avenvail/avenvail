export interface CapabilityFeature {
  id: string
  name: string
  description: string
}

export interface CapabilityItem {
  key: string
  id: string
  version: number
  name: string
  features: CapabilityFeature[]
  canSendTest: boolean
}

export interface ProvidedCapability {
  key: string
  id: string
  version: number
  name: string
  features: string[]
}

export type ConnectionHosting = 'local' | 'self-hosted' | 'hosted' | 'gateway'

export interface ConnectionPreset {
  id: string
  name: string
  description: string
  icon: string
  settings: Record<string, unknown>
  hosting: ConnectionHosting
  docsPath: string | null
}

export interface ConnectionType {
  id: string
  name: string
  description: string
  icon: string
  pluginId: string
  pluginRelease: string
  timeoutSeconds: number
  settingsVersion: number
  canSendTest: boolean
  provides: ProvidedCapability[]
  settings: ObjectSchema
  presets: ConnectionPreset[]
}

export type CheckStatus = 'passed' | 'warning' | 'failed' | 'skipped'

export interface ConnectionCheck {
  id: string
  name: string
  status: CheckStatus
  message: string | null
  optional: boolean
}

export type TestStatus = 'passed' | 'warning' | 'failed' | 'unverified'

export interface ConnectionUsage {
  day: string
  requests: number
  inputTokens: number
  outputTokens: number
  chargedTokens: number
  unknownTokenRequests: number
}

export interface ConnectionLimits {
  perMinute: number | null
  perDay: number | null
  concurrent: number | null
  tokensPerDay?: number | null
}

export interface ConnectionItem {
  id: string
  typeId: string
  presetId: string | null
  hosting: ConnectionHosting | null
  installed: boolean
  name: string
  settings: Record<string, unknown>
  features: Record<string, string[]>
  provides: ProvidedCapability[]
  endpoint: string | null
  allowPrivateNetwork: boolean
  limits: ConnectionLimits
  lastTest: { at: string, status: TestStatus, passed: boolean, checks: ConnectionCheck[] | null } | null
  today: ConnectionUsage | null
  usedBy: { workflowId: string, name: string }[]
  revision: number
  createdAt: string
  updatedAt: string
}

export function isSecretValue(value: unknown): value is { set: boolean } {
  return !!value && typeof value === 'object' && !Array.isArray(value) && 'set' in value
}

export function useConnections() {
  const connections = useState<ConnectionItem[]>('connections', () => [])
  const types = useState<ConnectionType[]>('connection-types', () => [])
  const capabilities = useState<CapabilityItem[]>('connection-capabilities', () => [])
  const loaded = useState('connections-loaded', () => false)
  const { t, te } = useI18n()

  async function refresh() {
    const [list, catalogue] = await Promise.all([
      api<{ items: ConnectionItem[] }>('/api/v1/connections'),
      types.value.length ? null : api<{ items: ConnectionType[], capabilities: CapabilityItem[] }>('/api/v1/connection-types'),
    ])
    connections.value = list.items
    if (catalogue) {
      types.value = catalogue.items
      capabilities.value = catalogue.capabilities
    }
    loaded.value = true
  }

  function upsert(item: ConnectionItem) {
    const i = connections.value.findIndex(c => c.id === item.id)
    if (i >= 0) connections.value.splice(i, 1, item)
    else connections.value = [...connections.value, item].sort((a, b) => a.name.localeCompare(b.name))
  }

  function remove(id: string) {
    connections.value = connections.value.filter(c => c.id !== id)
  }

  function type(id: string | undefined) {
    return id ? types.value.find(x => x.id === id) : undefined
  }

  function text(typeId: string | undefined, part: string, fallback: string) {
    const key = `connectionTypes.${typeId}.${part}`
    return typeId && te(key, 'en') ? t(key) : fallback
  }

  function typeName(typeId: string | undefined) {
    return text(typeId, 'name', type(typeId)?.name ?? typeId ?? '')
  }

  function typeDescription(typeId: string | undefined) {
    return text(typeId, 'description', type(typeId)?.description ?? '')
  }

  function settingTitle(typeId: string, key: string, schema: SettingSchema) {
    return text(typeId, `settings.${key}.title`, schema.title ?? key)
  }

  function settingDescription(typeId: string, key: string, schema: SettingSchema) {
    return text(typeId, `settings.${key}.description`, schema.description ?? '')
  }

  function presetName(typeId: string, preset: ConnectionPreset) {
    return text(typeId, `presets.${preset.id}.name`, preset.name)
  }

  function presetDescription(typeId: string, preset: ConnectionPreset) {
    return text(typeId, `presets.${preset.id}.description`, preset.description)
  }

  function capabilityName(id: string, version = 1) {
    const key = `connections.capabilities.${id}`
    return te(key, 'en') ? t(key) : capabilities.value.find(c => c.id === id && c.version === version)?.name ?? id
  }

  /** A feature's name, for a versioned capability key such as http@1. */
  function featureName(capabilityKey: string, feature: string) {
    const capability = capabilities.value.find(c => c.key === capabilityKey)
    const key = `connections.features.${capability?.id ?? capabilityKey.split('@')[0]}.${feature}`
    return te(key, 'en') ? t(key) : capability?.features.find(f => f.id === feature)?.name ?? feature
  }

  /** Connections that provide the capability version with every feature. */
  function fitting(capability: string, version: number, features: string[] = []) {
    const key = `${capability}@${version}`
    return connections.value.filter(c => c.provides.some(p => p.key === key)
      && features.every(f => c.features[key]?.includes(f)))
  }

  function canSendTest(item: ConnectionItem) {
    return !!type(item.typeId)?.canSendTest
  }

  const byId = computed(() => new Map(connections.value.map(c => [c.id, c])))

  return { connections, types, capabilities, loaded, refresh, upsert, remove, type, typeName, typeDescription, settingTitle, settingDescription, presetName, presetDescription, capabilityName, featureName, fitting, canSendTest, byId }
}
