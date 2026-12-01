<script setup lang="ts">
const props = defineProps<{ connection: ConnectionItem | null }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ saved: [item: ConnectionItem], edit: [item: ConnectionItem] }>()

const { t } = useI18n()
const toast = useToast()
const me = useState<Me | null>('me')
const { types, typeName, typeDescription, settingTitle, settingDescription, upsert } = useConnections()

const typeId = ref('')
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
const required = computed(() => new Set(type.value?.settings.required ?? []))
const typeItems = computed(() => types.value.map(x => ({ label: typeName(x.id), value: x.id, icon: x.icon, description: typeDescription(x.id) })))
const isAdmin = computed(() => me.value?.role === 'admin')

watch(open, (value) => {
  if (!value) return
  const c = props.connection
  typeId.value = c?.typeId ?? types.value[0]?.id ?? ''
  name.value = c?.name ?? ''
  values.value = c ? Object.fromEntries(Object.entries(c.settings).filter(([, v]) => !isSecretValue(v))) : {}
  cleared.value = new Set()
  limits.value = { ...(c?.limits ?? { perMinute: null, perDay: null, concurrent: null }) }
  allowPrivate.value = c?.allowPrivateNetwork ?? false
  issues.value = []
  result.value = c
}, { immediate: true })

watch(typeId, () => {
  if (!editing.value) values.value = {}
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
      : await api<ConnectionItem>('/api/v1/connections', { method: 'POST', body: { typeId: typeId.value, ...body() } })
    upsert(item)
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
        <UFormField :label="t('connections.name')" required>
          <UInput v-model="name" maxlength="100" :placeholder="typeName(typeId)" class="w-full" data-testid="connection-name" />
        </UFormField>

        <UFormField
          v-for="[key, schema] in fields"
          :key="key"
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
          <USelect v-else-if="schema.enum" v-model="values[key] as string | undefined" :items="schema.enum" class="w-full" />
          <USwitch v-else-if="schema['x-type'] === 'boolean'" :model-value="(values[key] as boolean | undefined) ?? schema.default === true" @update:model-value="values[key] = $event" />
          <UInputNumber v-else-if="schema['x-type'] === 'number'" v-model="values[key] as number | undefined" :min="schema.minimum" :max="schema.maximum" class="w-full" />
          <UTextarea v-else-if="schema['x-multiline']" v-model="values[key] as string | undefined" :maxlength="schema.maxLength" autoresize class="w-full" />
          <UInput v-else v-model="values[key] as string | undefined" :maxlength="schema.maxLength" class="w-full" />
        </UFormField>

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
