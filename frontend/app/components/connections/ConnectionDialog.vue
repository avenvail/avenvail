<script setup lang="ts">
interface FormState {
  name: string
  values: Record<string, unknown>
  cleared: Set<string>
  limits: ConnectionLimits
  allowPrivate: boolean
  timeout: number | null
  test: ConnectionTestItem | null
}

const props = defineProps<{
  connection?: ConnectionItem | null
  /** Only services providing this capability key, such as ai.chat@1, with these features. */
  capability?: string
  features?: string[]
}>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ saved: [item: ConnectionItem] }>()

const { t } = useI18n()
const toast = useToast()
const me = useState<Me | null>('me')
const store = useConnections()
const { connections, types, services, serviceOf, settingTitle, settingDescription, settingPlaceholder, upsert } = store
const docs = useDocs()

const stage = ref<'pick' | 'configure'>('pick')
const service = ref<ConnectionService | null>(null)
const drafts = new Map<string, FormState>()
const form = ref<FormState>(blank())
const issues = ref<ValidationIssue[]>([])
const saving = ref(false)
const testing = ref(false)
const confirming = ref(false)
const inheriting = ref<AiInheritingWorkflow[] | null>(null)
const advancedOpen = ref(false)
const limitsOpen = ref(false)

const editing = computed(() => !!props.connection)
const isAdmin = computed(() => me.value?.role === 'admin')
const type = computed(() => types.value.find(x => x.id === service.value?.typeId))
const required = computed(() => new Set([...type.value?.settings.required ?? [], ...editing.value ? [] : service.value?.required ?? []]))
const isAi = computed(() => !!type.value?.provides.some(p => p.id === 'ai.chat'))
const offered = computed(() => {
  if (!props.capability) return services.value
  return services.value.filter((s) => {
    const p = types.value.find(x => x.id === s.typeId)?.provides.find(x => x.key === props.capability)
    return p && (!s.capabilities || s.capabilities.includes(p.key)) && (props.features ?? []).every(f => p.features.includes(f))
  })
})

function blank(): FormState {
  return { name: '', values: {}, cleared: new Set(), limits: { perMinute: null, perDay: null, concurrent: null, tokensPerDay: null }, allowPrivate: false, timeout: null, test: null }
}

function uniqueName(base: string) {
  const taken = new Set(connections.value.map(c => c.name.toLowerCase()))
  if (!taken.has(base.toLowerCase())) return base
  let n = 2
  while (taken.has(`${base} ${n}`.toLowerCase())) n++
  return `${base} ${n}`
}

watch(open, (value) => {
  if (!value) return
  drafts.clear()
  issues.value = []
  confirming.value = false
  inheriting.value = null
  advancedOpen.value = false
  limitsOpen.value = false
  const c = props.connection
  if (c) {
    service.value = serviceOf(c) ?? null
    form.value = {
      name: c.name,
      values: Object.fromEntries(Object.entries(c.settings).filter(([, v]) => !isSecretValue(v))),
      cleared: new Set(),
      limits: { tokensPerDay: null, ...c.limits },
      allowPrivate: c.allowPrivateNetwork,
      timeout: c.timeoutSeconds,
      test: c.lastTest,
    }
    stage.value = 'configure'
  }
  else {
    service.value = null
    stage.value = offered.value.length === 1 ? 'configure' : 'pick'
    if (offered.value.length === 1) pick(offered.value[0]!)
  }
}, { immediate: true })

function pick(s: ConnectionService) {
  service.value = s
  form.value = drafts.get(s.key) ?? { ...blank(), name: uniqueName(s.name), values: structuredClone(toRaw(s.settings)), allowPrivate: isAdmin.value && isLocal(s) }
  drafts.set(s.key, form.value)
  issues.value = []
  confirming.value = false
  advancedOpen.value = false
  limitsOpen.value = false
  stage.value = 'configure'
}

function isLocal(s: ConnectionService | null | undefined) {
  return s?.hosting === 'local' || s?.hosting === 'self-hosted'
}

const localService = computed(() => isLocal(service.value))

function back() {
  stage.value = 'pick'
  issues.value = []
}

const original = computed(() => JSON.stringify(props.connection ? settingsOf(props.connection) : null))

function settingsOf(c: ConnectionItem) {
  return Object.fromEntries(Object.entries(c.settings).filter(([, v]) => !isSecretValue(v)))
}

const settingsChanged = computed(() => !editing.value
  || form.value.cleared.size > 0
  || JSON.stringify(normalized(form.value.values)) !== JSON.stringify(normalized(settingsOf(props.connection!)))
  || Object.entries(type.value?.settings.properties ?? {}).some(([key, schema]) => schema['x-secret'] && !!form.value.values[key])
  || (form.value.timeout ?? null) !== (props.connection!.timeoutSeconds ?? null))

function normalized(values: Record<string, unknown>) {
  return Object.fromEntries(Object.entries(values).filter(([, v]) => v !== '' && v !== null && v !== undefined).sort(([a], [b]) => a.localeCompare(b)))
}

interface Field { key: string, schema: SettingSchema }

const fields = computed<Field[]>(() => Object.entries(type.value?.settings.properties ?? {}).map(([key, schema]) => ({ key, schema })))

function isAdvanced(f: Field) {
  if (service.value?.advanced.includes(f.key)) return true
  if (service.value?.primary.includes(f.key)) return false
  return !!f.schema['x-advanced']
}

const primary = computed(() => {
  const list = fields.value.filter(f => !isAdvanced(f))
  const hosted = service.value?.hosting === 'hosted' || service.value?.hosting === 'gateway'
  return hosted ? [...list.filter(f => f.schema['x-secret']), ...list.filter(f => !f.schema['x-secret'])] : list
})
const advanced = computed(() => fields.value.filter(isAdvanced))
const firstSecret = computed(() => primary.value.find(f => f.schema['x-secret'])?.key)

function secretSet(key: string) {
  const stored = props.connection?.settings[key]
  return isSecretValue(stored) && stored.set && !form.value.cleared.has(key)
}

function clearSecret(key: string) {
  form.value.cleared = new Set([...form.value.cleared, key])
  delete form.value.values[key]
}

function keepSecret(key: string) {
  const next = new Set(form.value.cleared)
  next.delete(key)
  form.value.cleared = next
}

function issueFor(key: string) {
  return issues.value.find(i => i.path === `/${key}` || i.path?.startsWith(`/${key}/`))?.message
}

function placeholder(f: Field) {
  if (f.schema['x-secret'] && secretSet(f.key)) return t('connections.secretKept')
  return service.value ? settingPlaceholder(service.value.typeId, f.key, f.schema) : undefined
}

function settingsBody() {
  const settings: Record<string, unknown> = {}
  for (const { key, schema } of fields.value) {
    const value = form.value.values[key]
    if (schema['x-secret']) settings[key] = form.value.cleared.has(key) && !value ? null : value ?? ''
    else settings[key] = value === '' || value === undefined ? null : value
  }
  return settings
}

const draft = computed<ConnectionDraft | undefined>(() => service.value && !editing.value
  ? { typeId: service.value.typeId, presetId: service.value.presetId, settings: settingsBody(), allowPrivateNetwork: isAdmin.value ? form.value.allowPrivate : undefined, timeoutSeconds: form.value.timeout }
  : undefined)

const host = computed(() => {
  const address = Object.entries(form.value.values).find(([key, v]) => typeof v === 'string' && /^https?:\/\//.test(v) && fields.value.some(f => f.key === key))?.[1] as string | undefined
  if (address) {
    try {
      return new URL(address).host
    }
    catch {
      return undefined
    }
  }
  if (!settingsChanged.value && props.connection?.endpoint) {
    try {
      return new URL(props.connection.endpoint).host
    }
    catch {
      return undefined
    }
  }
  return undefined
})

const disclosure = computed(() => {
  if (!host.value) return null
  const declared = service.value?.hosting ?? props.connection?.hosting
  const hosting = hostingFor(`http://${host.value}`, declared) ?? declared
  const kind = hosting === 'gateway' ? 'gateway' : hosting === 'hosted' ? 'hosted' : isAi.value ? 'ai' : 'other'
  return { text: t(`connections.disclosure.${kind}`, { host: host.value }), icon: hosting === 'local' || hosting === 'self-hosted' ? 'i-lucide-server' : 'i-lucide-globe' }
})

function defaultChanged(key: string) {
  return ((form.value.values[key] as string | undefined) || undefined) !== ((props.connection?.settings[key] as string | undefined) || undefined)
}

const languageModelChanged = computed(() => editing.value && isAi.value && defaultChanged('defaultModel'))
const decisionModelChanged = computed(() => editing.value && isAi.value && defaultChanged('defaultDecisionModel'))
const extractionModelChanged = computed(() => editing.value && isAi.value && defaultChanged('defaultExtractionModel'))
const modelChanged = computed(() => languageModelChanged.value || decisionModelChanged.value || extractionModelChanged.value)

watch(modelChanged, async (changed) => {
  if (!changed || inheriting.value) return
  const id = props.connection!.id
  const lists = await Promise.all([
    languageModelChanged.value ? inheritingWorkflows(id, 'ai.chat') : [],
    decisionModelChanged.value ? inheritingWorkflows(id, 'ai.decide') : [],
    extractionModelChanged.value ? inheritingWorkflows(id, 'ai.extract') : [],
  ]).catch(() => null)
  inheriting.value = lists ? mergeInheriting(lists.flat()) : null
})

const published = computed(() => props.connection?.usedBy ?? [])
const needsConfirm = computed(() => editing.value && published.value.length > 0 && settingsChanged.value)

function body() {
  const limits = form.value.limits
  return {
    name: form.value.name.trim(),
    settings: settingsBody(),
    limits: { perMinute: limits.perMinute || null, perDay: limits.perDay || null, concurrent: limits.concurrent || null, tokensPerDay: isAi.value ? limits.tokensPerDay || null : null },
    allowPrivateNetwork: isAdmin.value ? form.value.allowPrivate : undefined,
    timeoutSeconds: editing.value ? form.value.timeout ?? 0 : form.value.timeout || null,
  }
}

function fail(e: unknown, title: string) {
  const problem = (e as { data?: { args?: { issues?: ValidationIssue[] } } }).data
  issues.value = problem?.args?.issues ?? []
  if (issues.value.some(i => advanced.value.some(f => i.path?.startsWith(`/${f.key}`)))) advancedOpen.value = true
  toast.add({ title, description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
}

async function test() {
  if (!service.value) return
  testing.value = true
  issues.value = []
  try {
    if (editing.value && !settingsChanged.value) {
      const tested = await api<ConnectionItem>(`/api/v1/connections/${props.connection!.id}/test`, { method: 'POST' })
      upsert(tested)
      form.value.test = tested.lastTest
    }
    else {
      form.value.test = await api<ConnectionTestItem>('/api/v1/connections/draft/test', {
        method: 'POST',
        body: {
          typeId: service.value.typeId,
          presetId: editing.value ? undefined : service.value.presetId,
          connectionId: props.connection?.id,
          settings: settingsBody(),
          allowPrivateNetwork: isAdmin.value ? form.value.allowPrivate : undefined,
          timeoutSeconds: form.value.timeout ?? (editing.value ? 0 : null),
        },
      })
    }
  }
  catch (e) {
    fail(e, t('connections.testError'))
  }
  finally {
    testing.value = false
  }
}

async function save() {
  if (!service.value) return
  if (needsConfirm.value && !confirming.value) {
    confirming.value = true
    return
  }
  saving.value = true
  issues.value = []
  try {
    const item = editing.value
      ? await api<ConnectionItem>(`/api/v1/connections/${props.connection!.id}`, { method: 'PATCH', body: body() })
      : await api<ConnectionItem>('/api/v1/connections', { method: 'POST', body: { typeId: service.value.typeId, presetId: service.value.presetId, ...body() } })
    upsert(item)
    emit('saved', item)
    toast.add({ title: t(editing.value ? 'connections.saved' : 'connections.added', { name: item.name }), color: 'success', icon: 'i-lucide-circle-check' })
    open.value = false
  }
  catch (e) {
    confirming.value = false
    fail(e, t(editing.value ? 'connections.saveError' : 'connections.createError'))
  }
  finally {
    saving.value = false
  }
}

const testStyle = computed(() => ({
  passed: { icon: 'i-lucide-circle-check', class: 'text-success' },
  warning: { icon: 'i-lucide-triangle-alert', class: 'text-warning' },
  failed: { icon: 'i-lucide-circle-x', class: 'text-error' },
  unverified: { icon: 'i-lucide-circle-help', class: 'text-muted' },
})[form.value.test?.status ?? 'unverified'])

const title = computed(() => {
  if (stage.value === 'pick') return t('connections.createTitle')
  if (editing.value) return t('connections.editTitle', { name: props.connection!.name })
  return t('connections.addService', { service: service.value?.name ?? '' })
})
</script>

<template>
  <UModal
    v-model:open="open"
    :title="title"
    :description="stage === 'pick' ? t('connections.pickHelp') : undefined"
    :ui="stage === 'pick' ? {
      content: 'w-[95vw] max-w-[840px] h-[min(620px,85dvh)] max-h-[85dvh] divide-y-0',
      header: 'border-b border-default min-h-0 py-3 sm:px-4',
      description: 'sr-only',
      body: 'p-0 sm:p-0 flex flex-col min-h-0 overflow-hidden',
      footer: 'border-t border-default py-2 sm:px-4 max-sm:hidden',
      close: 'top-2.5 end-2.5',
    } : { content: 'sm:max-w-[580px]', description: 'sr-only' }"
  >
    <template v-if="stage === 'configure' && service" #header>
      <div class="flex items-center gap-3 min-w-0 flex-1">
        <UButton
          v-if="!editing && offered.length > 1"
          icon="i-lucide-arrow-left"
          color="neutral"
          variant="ghost"
          size="sm"
          :aria-label="t('connections.back')"
          data-testid="connection-back"
          @click="back"
        />
        <ConnectionsServiceLogo :logo="service.logo" size="lg" />
        <div class="min-w-0 flex-1">
          <h2 class="text-highlighted font-semibold truncate">
            {{ title }}
          </h2>
          <p class="text-meta text-muted truncate">
            {{ editing ? service.name : service.description }}
          </p>
        </div>
        <UButton icon="i-lucide-x" color="neutral" variant="ghost" size="sm" :aria-label="t('common.close')" @click="open = false" />
      </div>
    </template>

    <template #body>
      <ConnectionsServicePicker v-if="stage === 'pick'" :services="offered" @pick="pick" />

      <form v-else-if="service && type" id="connection-form" class="space-y-4" data-testid="connection-form" @submit.prevent="save">
        <p v-if="service.setup && !editing" class="text-sm text-muted" data-testid="connection-setup">
          {{ service.setup }}
        </p>
        <UFormField :label="t('connections.name')" required>
          <UInput v-model="form.name" maxlength="100" class="w-full" data-testid="connection-name" />
        </UFormField>

        <ConnectionsSettingInput
          v-for="f in primary"
          :key="f.key"
          v-model="form.values[f.key]"
          :field-key="f.key"
          :schema="f.schema"
          :type-id="service.typeId"
          :label="settingTitle(service.typeId, f.key, f.schema)"
          :help="settingDescription(service.typeId, f.key, f.schema)"
          :placeholder="placeholder(f)"
          :required="required.has(f.key) && !secretSet(f.key)"
          :error="issueFor(f.key)"
          :secret-set="secretSet(f.key)"
          :cleared="form.cleared.has(f.key)"
          :setup-url="f.key === firstSecret ? service.setupUrl : null"
          :connection-id="connection?.id"
          :draft="draft"
          @clear="clearSecret(f.key)"
          @keep="keepSecret(f.key)"
        />
        <p v-if="!firstSecret && (service.setupUrl || service.docsPath)" class="text-meta text-muted flex gap-3">
          <ULink v-if="service.setupUrl" :to="service.setupUrl" target="_blank" class="inline-flex items-center gap-1 text-highlighted hover:underline">
            {{ t('connections.setupGuide') }}<UIcon name="i-lucide-arrow-up-right" class="size-3" />
          </ULink>
          <ULink v-if="service.docsPath" :to="docs(service.docsPath)" target="_blank" class="hover:underline">
            {{ t('connections.avenvailGuide') }}
          </ULink>
        </p>

        <UFormField v-if="isAdmin && localService" :label="t('connections.privateNetwork')" :help="t('connections.privateNetworkHelp')">
          <USwitch v-model="form.allowPrivate" data-testid="connection-private" />
        </UFormField>

        <div v-if="modelChanged && inheriting?.length" class="text-sm text-warning" data-testid="connection-inheriting">
          <p>{{ t('connections.defaultModelChanged') }}</p>
          <ul class="list-disc ps-5">
            <li v-for="w in inheriting" :key="w.workflowId">
              {{ w.name }}<span v-if="w.published" class="text-muted"> · {{ t('connections.published') }}</span>
            </li>
          </ul>
        </div>

        <UCollapsible v-model:open="advancedOpen" class="border-t border-default pt-2">
          <UButton
            color="neutral"
            variant="ghost"
            :label="t('connections.advancedSettings')"
            trailing-icon="i-lucide-chevron-down"
            class="px-0 w-full justify-between"
            :ui="{ trailingIcon: 'transition-transform group-data-[state=open]:rotate-180' }"
            data-testid="connection-advanced"
          />
          <template #content>
            <div class="space-y-4 pt-2">
              <ConnectionsSettingInput
                v-for="f in advanced"
                :key="f.key"
                v-model="form.values[f.key]"
                :field-key="f.key"
                :schema="f.schema"
                :type-id="service.typeId"
                :label="settingTitle(service.typeId, f.key, f.schema)"
                :help="settingDescription(service.typeId, f.key, f.schema)"
                :placeholder="placeholder(f)"
                :required="required.has(f.key) && !secretSet(f.key)"
                :error="issueFor(f.key)"
                :secret-set="secretSet(f.key)"
                :cleared="form.cleared.has(f.key)"
                :connection-id="connection?.id"
                :draft="draft"
                @clear="clearSecret(f.key)"
                @keep="keepSecret(f.key)"
              />
              <UFormField :label="t('connections.timeout')" :help="t('connections.timeoutHelp')">
                <UInputNumber
                  v-model="form.timeout as number | undefined"
                  :min="1"
                  :max="type.timeoutSeconds"
                  :placeholder="t('connections.timeoutDefault', { n: type.timeoutSeconds })"
                  class="w-full"
                  data-testid="connection-timeout"
                />
              </UFormField>
              <UFormField v-if="isAdmin && !localService" :label="t('connections.privateNetwork')" :help="t('connections.privateNetworkHelp')">
                <USwitch v-model="form.allowPrivate" data-testid="connection-private" />
              </UFormField>
            </div>
          </template>
        </UCollapsible>

        <UCollapsible v-model:open="limitsOpen" class="border-t border-default pt-2">
          <UButton
            color="neutral"
            variant="ghost"
            :label="t('connections.limits')"
            trailing-icon="i-lucide-chevron-down"
            class="px-0 w-full justify-between"
            :ui="{ trailingIcon: 'transition-transform group-data-[state=open]:rotate-180' }"
            data-testid="connection-limits"
          />
          <template #content>
            <div class="grid sm:grid-cols-2 gap-3 pt-2">
              <UFormField :label="t('connections.perDay')">
                <UInputNumber v-model="form.limits.perDay as number | undefined" :min="1" :max="1000000" :placeholder="t('connections.noLimit')" class="w-full" data-testid="connection-per-day" />
              </UFormField>
              <UFormField v-if="isAi" :label="t('connections.tokensPerDay')">
                <UInputNumber v-model="form.limits.tokensPerDay as number | undefined" :min="1" :max="1000000000" :placeholder="t('connections.noLimit')" class="w-full" data-testid="connection-tokens-per-day" />
              </UFormField>
              <UFormField :label="t('connections.perMinute')">
                <UInputNumber v-model="form.limits.perMinute as number | undefined" :min="1" :max="10000" :placeholder="t('connections.noLimit')" class="w-full" />
              </UFormField>
              <UFormField :label="t('connections.concurrent')">
                <UInputNumber v-model="form.limits.concurrent as number | undefined" :min="1" :max="16" :placeholder="t('connections.noLimit')" class="w-full" />
              </UFormField>
              <p class="sm:col-span-2 text-meta text-muted">
                {{ t('connections.limitsHelp') }}
              </p>
            </div>
          </template>
        </UCollapsible>

        <p v-if="disclosure" class="flex items-start gap-2 text-meta text-muted" data-testid="connection-disclosure">
          <UIcon :name="disclosure.icon" class="size-3.5 shrink-0 mt-0.5" />
          {{ disclosure.text }}
        </p>

        <div v-if="form.test" class="rounded-md bg-elevated/50 p-3 space-y-2" data-testid="connection-test-result">
          <p class="text-sm font-medium text-highlighted">
            {{ t(`connections.testResult.${form.test.status}`) }}
          </p>
          <ConnectionsConnectionChecks v-if="form.test.checks" :checks="form.test.checks" />
        </div>

        <UAlert
          v-if="confirming"
          color="warning"
          variant="subtle"
          icon="i-lucide-triangle-alert"
          :title="t('connections.confirmTitle', published.length)"
          :description="t('connections.confirmHelp', { workflows: published.map(w => w.name).join(', ') })"
          data-testid="connection-confirm"
        />
      </form>
    </template>

    <template v-if="stage === 'pick'" #footer>
      <div class="flex items-center gap-4 text-xs text-muted w-full">
        <span class="flex items-center gap-1"><UKbd value="arrowup" /><UKbd value="arrowdown" />{{ t('connections.picker.move') }}</span>
        <span class="flex items-center gap-1"><UKbd value="enter" />{{ t('connections.picker.choose') }}</span>
        <span class="flex items-center gap-1"><UKbd value="escape" />{{ t('connections.picker.close') }}</span>
        <span class="ms-auto tabular-nums">{{ t('connections.picker.count', offered.length) }}</span>
      </div>
    </template>
    <template v-else-if="stage === 'configure'" #footer>
      <div class="flex flex-wrap items-center gap-2 w-full">
        <UButton
          color="neutral"
          variant="outline"
          icon="i-lucide-plug-zap"
          :loading="testing"
          :disabled="saving"
          data-testid="connection-test"
          @click="test"
        >
          {{ t('connections.testConnection') }}
        </UButton>
        <span v-if="form.test && !testing" class="inline-flex items-center gap-1 text-sm" :class="testStyle.class" data-testid="connection-test-status">
          <UIcon :name="testStyle.icon" class="size-4" />
          {{ t(`connections.lastTest.${form.test.status}`) }}
        </span>
        <div class="flex-1" />
        <UButton color="neutral" variant="ghost" @click="confirming ? confirming = false : open = false">
          {{ t('common.cancel') }}
        </UButton>
        <UButton
          type="submit"
          form="connection-form"
          :color="confirming ? 'warning' : 'primary'"
          :loading="saving"
          :disabled="!form.name.trim() || testing"
          data-testid="connection-save"
        >
          {{ confirming ? t('connections.saveAnyway') : editing ? t('common.save') : t('connections.add') }}
        </UButton>
      </div>
    </template>
  </UModal>
</template>
