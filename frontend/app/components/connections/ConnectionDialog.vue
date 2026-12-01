<script setup lang="ts">
const props = defineProps<{ connection: ConnectionItem | null }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ saved: [item: ConnectionItem], edit: [item: ConnectionItem] }>()

const { t } = useI18n()
const toast = useToast()
const me = useState<Me | null>('me')
const { types, typeName, typeDescription, settingTitle, settingDescription, presetName, presetDescription, upsert } = useConnections()
const docs = useDocs()

const typeId = ref('')
const presetId = ref<string | undefined>()
const name = ref('')
const values = ref<Record<string, unknown>>({})
const cleared = ref(new Set<string>())
const limits = ref<ConnectionLimits>({ perMinute: null, perDay: null, concurrent: null })
const allowPrivate = ref(false)
const saving = ref(false)
const testing = ref(false)
const issues = ref<ValidationIssue[]>([])
const result = ref<ConnectionItem | null>(null)

const editing = computed(() => !!props.connection)
const type = computed(() => types.value.find(x => x.id === typeId.value))
const fields = computed(() => Object.entries(type.value?.settings.properties ?? {}))
const showAdvanced = ref(false)
const layout = computed(() => {
  const main = fields.value.filter(([, schema]) => !schema['x-advanced']).map(([key, schema]) => ({ key, schema, toggle: false }))
  const advanced = fields.value.filter(([, schema]) => schema['x-advanced']).map(([key, schema]) => ({ key, schema, toggle: false }))
  return advanced.length ? [...main, { key: '__advanced__', schema: undefined, toggle: true }, ...advanced] : main
})
const presets = computed(() => type.value?.presets ?? [])
const preset = computed(() => presets.value.find(p => p.id === (editing.value ? props.connection?.presetId : presetId.value)))
const presetItems = computed(() => presets.value.map(p => ({ label: presetName(typeId.value, p), value: p.id, icon: p.icon, description: presetDescription(typeId.value, p) })))
const hosting = computed(() => editing.value ? props.connection?.hosting : preset.value?.hosting)
const host = computed(() => {
  const address = values.value.baseUrl
  if (typeof address !== 'string' || !address) return undefined
  try {
    return new URL(address).host
  }
  catch {
    return address
  }
})
const isAi = computed(() => !!type.value?.provides.some(p => p.id === 'ai.chat'))
const originalModel = computed(() => (props.connection?.settings.defaultModel as string | null | undefined) || undefined)
const inheriting = ref<AiInheritingWorkflow[] | null>(null)
const aiModels = useAiModels(() => result.value?.id && isAi.value ? result.value.id : undefined)
const required = computed(() => new Set(type.value?.settings.required ?? []))
const typeItems = computed(() => types.value.map(x => ({ label: typeName(x.id), value: x.id, icon: x.icon, description: typeDescription(x.id) })))
const isAdmin = computed(() => me.value?.role === 'admin')

watch(open, (value) => {
  if (!value) return
  const c = props.connection
  typeId.value = c?.typeId ?? types.value[0]?.id ?? ''
  inheriting.value = null
  showAdvanced.value = false
  name.value = c?.name ?? ''
  if (c) values.value = Object.fromEntries(Object.entries(c.settings).filter(([, v]) => !isSecretValue(v)))
  else applyPreset(types.value.find(x => x.id === typeId.value)?.presets[0]?.id)
  cleared.value = new Set()
  limits.value = { ...(c?.limits ?? { perMinute: null, perDay: null, concurrent: null }) }
  allowPrivate.value = c?.allowPrivateNetwork ?? false
  issues.value = []
  result.value = c
}, { immediate: true })

function applyPreset(id: string | undefined) {
  presetId.value = id
  const chosen = presets.value.find(p => p.id === id)
  values.value = chosen ? structuredClone(toRaw(chosen.settings)) : {}
}

watch(typeId, () => {
  if (!editing.value) applyPreset(presets.value[0]?.id)
})

watch(() => values.value.defaultModel, async (value) => {
  if (!editing.value || !isAi.value || (value || undefined) === originalModel.value) {
    inheriting.value = null
    return
  }
  if (inheriting.value) return
  inheriting.value = await inheritingWorkflows(props.connection!.id).catch(() => null)
})

function secretSet(key: string) {
  const stored = props.connection?.settings[key]
  return isSecretValue(stored) && stored.set && !cleared.value.has(key)
}

function clearSecret(key: string) {
  cleared.value = new Set([...cleared.value, key])
  delete values.value[key]
}

function keepSecret(key: string) {
  const next = new Set(cleared.value)
  next.delete(key)
  cleared.value = next
}

function issueFor(key: string) {
  return issues.value.find(i => i.path === `/${key}` || i.path?.startsWith(`/${key}/`))?.message
}

function body() {
  const settings: Record<string, unknown> = {}
  for (const [key, schema] of fields.value) {
    const value = values.value[key]
    if (schema['x-secret']) {
      if (cleared.value.has(key) && !value) settings[key] = null
      else settings[key] = value ?? ''
    }
    else {
      settings[key] = value === '' || value === undefined ? null : value
    }
  }
  return {
    name: name.value.trim(),
    settings,
    limits: { perMinute: limits.value.perMinute || null, perDay: limits.value.perDay || null, concurrent: limits.value.concurrent || null },
    allowPrivateNetwork: isAdmin.value ? allowPrivate.value : undefined,
  }
}

async function save() {
  saving.value = true
  issues.value = []
  try {
    const item = editing.value
      ? await api<ConnectionItem>(`/api/v1/connections/${props.connection!.id}`, { method: 'PATCH', body: body() })
      : await api<ConnectionItem>('/api/v1/connections', { method: 'POST', body: { typeId: typeId.value, presetId: presetId.value, ...body() } })
    upsert(item)
    result.value = item
    if (isAi.value) aiModels.refresh().catch(() => {})
    emit('saved', item)
    testing.value = true
    const tested = await api<ConnectionItem>(`/api/v1/connections/${item.id}/test`, { method: 'POST' }).catch(() => item)
    upsert(tested)
    result.value = tested
    if (tested.lastTest?.passed) open.value = false
    else if (!editing.value) emit('edit', tested)
  }
  catch (e) {
    const problem = (e as { data?: { args?: { issues?: ValidationIssue[] } } }).data
    issues.value = problem?.args?.issues ?? []
    if (issues.value.some(i => fields.value.some(([key, schema]) => schema['x-advanced'] && i.path?.startsWith(`/${key}`)))) showAdvanced.value = true
    toast.add({ title: t(editing.value ? 'connections.saveError' : 'connections.createError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    saving.value = false
    testing.value = false
  }
}
</script>

<template>
  <UModal
    v-model:open="open"
    :title="editing ? t('connections.editTitle', { name: connection!.name }) : t('connections.createTitle')"
    :description="t('connections.dialogHelp')"
  >
    <template #body>
      <form id="connection-form" class="space-y-4" data-testid="connection-form" @submit.prevent="save">
        <UFormField v-if="!editing" :label="t('connections.type')" :help="typeDescription(typeId)" required>
          <USelect v-model="typeId" :items="typeItems" class="w-full" data-testid="connection-type" />
        </UFormField>
        <UFormField v-if="!editing && presets.length" :label="t('connections.preset')" :help="t('connections.presetHelp')">
          <USelect :model-value="presetId" :items="presetItems" class="w-full" data-testid="connection-preset" @update:model-value="applyPreset($event as string)" />
          <template v-if="preset?.docsPath" #hint>
            <ULink :to="docs(preset.docsPath)" target="_blank" class="text-xs">
              {{ t('connections.presetDocs') }}
            </ULink>
          </template>
        </UFormField>
        <UFormField :label="t('connections.name')" required>
          <UInput v-model="name" maxlength="100" :placeholder="typeName(typeId)" class="w-full" data-testid="connection-name" />
        </UFormField>

        <template v-for="{ key, schema, toggle } in layout" :key="key">
          <UButton
            v-if="toggle"
            color="neutral"
            variant="ghost"
            :label="t('connections.advancedSettings')"
            :trailing-icon="showAdvanced ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
            class="px-0 w-full justify-between border-t border-default rounded-none pt-3"
            data-testid="connection-advanced"
            @click="showAdvanced = !showAdvanced"
          />
          <UFormField
            v-else-if="schema && (!schema['x-advanced'] || showAdvanced)"
            :label="settingTitle(typeId, key, schema)"
            :help="settingDescription(typeId, key, schema)"
            :required="required.has(key) && !secretSet(key)"
            :error="issueFor(key)"
            :data-testid="`connection-setting-${key}`"
          >
            <template v-if="schema['x-secret']">
              <div class="flex items-start gap-2">
                <UTextarea
                  v-if="schema['x-multiline']"
                  v-model="values[key] as string | undefined"
                  :placeholder="secretSet(key) ? t('connections.secretKept') : undefined"
                  :maxlength="schema.maxLength"
                  autoresize
                  :rows="2"
                  autocomplete="off"
                  spellcheck="false"
                  class="w-full font-mono"
                />
                <UInput
                  v-else
                  v-model="values[key] as string | undefined"
                  type="password"
                  :placeholder="secretSet(key) ? t('connections.secretKept') : undefined"
                  :maxlength="schema.maxLength"
                  autocomplete="off"
                  class="w-full"
                />
                <UButton v-if="secretSet(key) && !required.has(key)" color="neutral" variant="ghost" size="sm" :label="t('connections.secretClear')" @click="clearSecret(key)" />
              </div>
              <p v-if="cleared.has(key)" class="mt-1 text-sm text-muted flex items-center gap-2">
                {{ t('connections.secretCleared') }}
                <UButton size="xs" color="neutral" variant="link" class="px-0" :label="t('connections.secretUndo')" @click="keepSecret(key)" />
              </p>
            </template>
            <AiModelPicker v-else-if="schema['x-editor'] === 'ai-model' && editing" v-model="values[key] as string | undefined" :connection-id="connection!.id" />
            <USelect v-else-if="schema.enum" v-model="values[key] as string | undefined" :items="schema.enum" class="w-full" />
            <USwitch v-else-if="schema['x-type'] === 'boolean'" :model-value="(values[key] as boolean | undefined) ?? schema.default === true" @update:model-value="values[key] = $event" />
            <UInputNumber v-else-if="schema['x-type'] === 'number'" v-model="values[key] as number | undefined" :min="schema.minimum" :max="schema.maximum" class="w-full" />
            <UTextarea v-else-if="schema['x-multiline']" v-model="values[key] as string | undefined" :maxlength="schema.maxLength" autoresize class="w-full" />
            <UInput v-else v-model="values[key] as string | undefined" :maxlength="schema.maxLength" class="w-full" />
            <div v-if="schema['x-editor'] === 'ai-model' && inheriting" class="mt-2 text-sm text-warning" data-testid="connection-inheriting">
              <template v-if="inheriting.length">
                <p>{{ t('connections.defaultModelChanged') }}</p>
                <ul class="list-disc ps-5">
                  <li v-for="w in inheriting" :key="w.workflowId">
                    {{ w.name }}
                  </li>
                </ul>
              </template>
              <p v-else class="text-muted">
                {{ t('connections.defaultModelChangedNone') }}
              </p>
            </div>
          </UFormField>
        </template>

        <UAlert
          v-if="hosting"
          :icon="hosting === 'local' || hosting === 'self-hosted' ? 'i-lucide-server' : 'i-lucide-cloud'"
          color="neutral"
          variant="subtle"
          :title="t(`connections.hosting.${hosting}`)"
          :description="host ? t('connections.hostingNote', { host }) : undefined"
          data-testid="connection-hosting"
        />

        <UCollapsible class="border-t border-default pt-3">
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
            <div class="space-y-3 pt-3">
              <p class="text-sm text-muted">
                {{ t('connections.limitsHelp') }}
              </p>
              <div class="grid sm:grid-cols-3 gap-3">
                <UFormField :label="t('connections.perMinute')">
                  <UInputNumber v-model="limits.perMinute as number | undefined" :min="1" :max="10000" class="w-full" />
                </UFormField>
                <UFormField :label="t('connections.perDay')">
                  <UInputNumber v-model="limits.perDay as number | undefined" :min="1" :max="1000000" class="w-full" data-testid="connection-per-day" />
                </UFormField>
                <UFormField :label="t('connections.concurrent')">
                  <UInputNumber v-model="limits.concurrent as number | undefined" :min="1" :max="16" class="w-full" />
                </UFormField>
              </div>
              <UFormField v-if="isAdmin" :label="t('connections.privateNetwork')" :help="t('connections.privateNetworkHelp')">
                <USwitch v-model="allowPrivate" data-testid="connection-private" />
              </UFormField>
            </div>
          </template>
        </UCollapsible>

        <div v-if="result?.lastTest?.checks" class="border-t border-default pt-3 space-y-2" data-testid="connection-test-result">
          <p class="text-sm font-medium text-highlighted">
            {{ t(`connections.testResult.${result.lastTest.status}`) }}
          </p>
          <ConnectionsConnectionChecks :checks="result.lastTest.checks" />
        </div>
      </form>
    </template>
    <template #footer>
      <div class="flex justify-end gap-2 w-full">
        <UButton color="neutral" variant="ghost" @click="open = false">
          {{ t('common.cancel') }}
        </UButton>
        <UButton type="submit" form="connection-form" :loading="saving" :disabled="!name.trim() || !typeId" data-testid="connection-save">
          {{ testing ? t('connections.testing') : editing ? t('connections.saveAndTest') : t('connections.createAndTest') }}
        </UButton>
      </div>
    </template>
  </UModal>
</template>
