<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, siblings: Record<string, unknown>, connectionId?: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext> | null>('workflow-field', null)
const { t } = useI18n()
const connection = computed(() => {
  if (props.connectionId) return props.connectionId
  const key = Object.entries(ctx?.value.node?.settings.properties ?? {}).find(([, s]) => s['x-type'] === 'connection')?.[0] ?? 'connection'
  return (props.siblings[key] as { id?: string } | undefined)?.id
})
const { catalog, loading, error, refresh } = useAiModels(connection)
const inherit = '__default__'
const chosen = computed(() => typeof model.value === 'string' && model.value ? model.value : '')

const featureNames = ['images', 'structured-output', 'json-mode'] as const

function supported(m: AiModelItem | undefined) {
  return featureNames.filter(f => m?.features[f]?.supported).map(f => t(`automations.ai.features.${f}`))
}

const defaultModel = computed(() => catalog.value?.defaultModel ?? null)
const items = computed(() => {
  const models = catalog.value?.models ?? []
  const list = [
    {
      label: t('automations.ai.inherit'),
      value: inherit,
      icon: 'i-lucide-link-2',
      description: defaultModel.value ? t('automations.ai.inheritModel', { model: defaultModel.value }) : t('automations.ai.noDefault'),
    },
    ...models.map(m => ({
      label: m.name || m.id,
      value: m.id,
      icon: 'i-lucide-cpu',
      description: [m.name && m.name !== m.id ? m.id : '', supported(m).join(' · ')].filter(Boolean).join(' · ') || undefined,
    })),
  ]
  if (chosen.value && !models.some(m => m.id === chosen.value)) list.push({ label: chosen.value, value: chosen.value, icon: 'i-lucide-cpu', description: t('automations.ai.notListed') })
  return list
})

const value = computed({
  get: () => chosen.value || inherit,
  set: (v: string) => { model.value = v && v !== inherit ? v : undefined },
})

function create(text: string) {
  const id = text.trim()
  if (id) value.value = id
}

const effective = computed(() => catalog.value?.models.find(m => m.id === (chosen.value || defaultModel.value)))
const features = computed(() => featureNames.map(f => ({ name: t(`automations.ai.features.${f}`), feature: effective.value?.features[f] })).filter(f => f.feature))
const listedMissing = computed(() => !!chosen.value && !!catalog.value?.models.length && !catalog.value.models.some(m => m.id === chosen.value))

function featureState(f: AiFeatureState | undefined) {
  if (!f || f.supported === null) return t('automations.ai.featureUnknown')
  return f.supported ? t('automations.ai.featureYes', { source: t(`automations.ai.sources.${f.source}`) }) : t('automations.ai.featureNo')
}
</script>

<template>
  <div class="space-y-1.5">
    <USelectMenu
      :id="id"
      v-model="value"
      :items="items"
      value-key="value"
      :icon="value === inherit ? 'i-lucide-link-2' : 'i-lucide-cpu'"
      :create-item="{ position: 'bottom', when: 'always' }"
      :loading="loading"
      :disabled="ctx?.readonly || !connection"
      :placeholder="connection ? placeholder : t('automations.ai.connectionFirst')"
      :search-input="{ placeholder: t('automations.ai.searchModels') }"
      class="w-full"
      :ui="{ value: value === inherit ? 'text-muted' : '' }"
      data-testid="ai-model"
      @create="create"
    >
      <template #default>
        <span v-if="value === inherit" class="truncate">
          {{ defaultModel ? t('automations.ai.inheritValue', { model: defaultModel }) : t('automations.ai.inherit') }}
        </span>
        <span v-else class="truncate font-mono text-xs">{{ chosen }}</span>
      </template>
    </USelectMenu>
    <p v-if="listedMissing" class="text-meta text-warning flex items-start gap-1">
      <UIcon name="i-lucide-triangle-alert" class="size-3.5 shrink-0 mt-0.5" />
      {{ t('automations.ai.notListedHelp') }}
    </p>
    <dl v-if="features.length" class="text-meta text-muted flex flex-wrap gap-x-3">
      <div v-for="f in features" :key="f.name" class="flex gap-1">
        <dt>{{ f.name }}:</dt>
        <dd>{{ featureState(f.feature) }}</dd>
      </div>
    </dl>
    <p v-if="catalog?.stale || (connection && error)" class="text-meta text-muted flex items-center gap-1">
      <span>{{ catalog?.stale ? t('automations.ai.stale') : t('automations.ai.noList') }}</span>
      <UButton v-if="catalog?.canList !== false" size="xs" variant="link" color="neutral" class="p-0" :label="t('automations.ai.refresh')" :loading="loading" @click="refresh().catch(() => {})" />
    </p>
  </div>
</template>
