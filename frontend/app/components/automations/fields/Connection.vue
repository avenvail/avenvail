<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, size?: 'sm' | 'md' }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const store = useConnections()
if (!store.loaded.value) store.refresh().catch(() => {})

const capability = computed(() => props.schema['x-capability'] ?? '')
const version = computed(() => props.schema['x-capability-version'] ?? 1)
const items = computed(() => store
  .fitting(capability.value, version.value, props.schema['x-features'] ?? [])
  .map(c => ({ label: c.name, value: c.id, icon: store.type(c.typeId)?.icon || 'i-lucide-plug', description: store.typeName(c.typeId) })))
const needs = computed(() => {
  const key = `${capability.value}@${version.value}`
  const features = (props.schema['x-features'] ?? []).map(f => store.featureName(key, f))
  const name = store.capabilityName(capability.value, version.value)
  return features.length ? t('automations.values.connectionNeedsFeatures', { capability: name, features: features.join(', ') }) : t('automations.values.connectionNeeds', { capability: name })
})

const value = computed({
  get: () => (model.value as { id?: string } | undefined)?.id,
  set: (v: string | undefined) => {
    model.value = v ? { id: v } : undefined
  },
})
const selected = computed(() => items.value.find(i => i.value === value.value))
const missing = computed(() => !!value.value && store.loaded.value && !store.byId.value.get(value.value))
</script>

<template>
  <div class="space-y-1">
    <USelectMenu
      :id="id"
      v-model="value"
      :items="items"
      value-key="value"
      :icon="selected?.icon ?? 'i-lucide-plug'"
      :placeholder="placeholder ?? t('automations.values.chooseConnection')"
      :disabled="ctx.readonly"
      :size="size"
      class="w-full"
      data-testid="connection-picker"
    >
      <template #empty>
        <div class="text-sm text-muted space-y-1 text-start">
          <p>{{ needs }}</p>
          <NuxtLink to="/automations?tab=connections" class="text-highlighted hover:underline">
            {{ t('automations.values.addConnection') }}
          </NuxtLink>
        </div>
      </template>
    </USelectMenu>
    <p v-if="missing" class="text-meta text-warning">
      {{ t('automations.values.connectionMissing') }}
    </p>
  </div>
</template>
