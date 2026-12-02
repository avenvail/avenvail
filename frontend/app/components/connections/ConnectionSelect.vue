<script setup lang="ts">
const props = defineProps<{
  capability: string
  version?: number
  features?: string[]
  disabled?: boolean
  placeholder?: string
  size?: 'sm' | 'md'
  id?: string
}>()
const model = defineModel<string | undefined>()

const { t, te } = useI18n()
const store = useConnections()
if (!store.loaded.value) store.refresh().catch(() => {})

const key = computed(() => `${props.capability}@${props.version ?? 1}`)
const ADD = '__add__'
const adding = ref(false)

const shown = computed(() => {
  const list = store.fitting(props.capability, props.version ?? 1, props.features ?? [])
  const current = model.value ? store.byId.value.get(model.value) : undefined
  return current && !list.includes(current) ? [current, ...list] : list
})

const options = computed(() => shown.value.map(c => ({
  label: c.name,
  value: c.id,
  icon: store.serviceOf(c)?.logo || store.type(c.typeId)?.icon || 'i-lucide-plug',
  description: (store.serviceOf(c)?.name ?? store.typeName(c.typeId)) === c.name ? undefined : store.serviceOf(c)?.name ?? store.typeName(c.typeId),
})))
const items = computed(() => [
  options.value,
  [{ label: t('connections.create'), value: ADD, icon: 'i-lucide-plus', description: undefined }],
])
const empty = computed(() => store.loaded.value && !model.value && shown.value.length === 0)

const needs = computed(() => {
  const features = (props.features ?? []).map(f => store.featureName(key.value, f))
  const name = store.capabilityName(props.capability, props.version ?? 1)
  return features.length ? t('automations.values.connectionNeedsFeatures', { capability: name, features: features.join(', ') }) : t('automations.values.connectionNeeds', { capability: name })
})

const setup = computed(() => te(`connections.setup.${props.capability}.text`, 'en') ? props.capability : null)

const value = computed({
  get: () => model.value,
  set: (v: string | undefined) => {
    if (v === ADD) adding.value = true
    else model.value = v
  },
})
const selected = computed(() => options.value.find(i => i.value === model.value))
const missing = computed(() => !!model.value && store.loaded.value && !store.byId.value.get(model.value))
</script>

<template>
  <div class="space-y-1">
    <div v-if="empty" class="space-y-1.5" data-testid="connection-picker-empty">
      <UButton
        :id="id"
        icon="i-lucide-plus"
        color="neutral"
        variant="outline"
        :size="size"
        :disabled="disabled"
        block
        data-testid="connection-create"
        @click="adding = true"
      >
        {{ t('connections.create') }}
      </UButton>
      <p class="text-meta text-muted">
        {{ needs }}
      </p>
      <div v-if="setup" class="space-y-1.5 rounded-md border border-default p-2.5 text-meta text-muted" data-testid="connection-setup">
        <p>{{ t(`connections.setup.${setup}.text`) }}</p>
        <code class="block rounded bg-elevated px-2 py-1 font-mono text-default select-all">{{ t(`connections.setup.${setup}.command`) }}</code>
        <AppDocsLink :path="t(`connections.setup.${setup}.docs`)" :label="t(`connections.setup.${setup}.link`)" />
      </div>
    </div>
    <USelectMenu
      v-else
      :id="id"
      v-model="value"
      :items="items"
      value-key="value"
      :icon="selected?.icon ?? 'i-lucide-plug'"
      :placeholder="placeholder ?? t('automations.values.chooseConnection')"
      :disabled="disabled"
      :size="size"
      class="w-full"
      data-testid="connection-picker"
    >
      <template #empty>
        <p class="text-sm text-muted text-start">
          {{ needs }}
        </p>
      </template>
    </USelectMenu>
    <p v-if="missing" class="text-meta text-warning">
      {{ t('automations.values.connectionMissing') }}
    </p>
    <ConnectionsConnectionDialog
      v-model:open="adding"
      :capability="key"
      :features="features"
      @saved="model = $event.id"
    />
  </div>
</template>
