<script setup lang="ts">
const props = defineProps<{ connectionId: string }>()

const { t } = useI18n()
const toast = useToast()
const { catalog, loading, refresh, setFeatures, check } = useAiModels(() => props.connectionId)

const query = ref('')
const checking = ref<string | null>(null)
const features = computed(() => aiModelFeatures.filter(f => catalog.value?.connectionFeatures.includes(f)))
const rows = computed(() => {
  const words = query.value.trim().toLowerCase()
  return (catalog.value?.models ?? []).filter(m => !words || m.id.toLowerCase().includes(words) || (m.name ?? '').toLowerCase().includes(words))
})
const shown = computed(() => rows.value.slice(0, 200))

async function reload() {
  try {
    await refresh()
  }
  catch (e) {
    toast.add({ title: t('ai.model.refreshError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

function icon(state: AiFeatureState | undefined) {
  if (!state || state.supported === null) return { name: 'i-lucide-circle-help', class: 'text-dimmed', label: t('ai.support.unknown') }
  return state.supported ? { name: 'i-lucide-check', class: 'text-default', label: t('ai.support.yes') } : { name: 'i-lucide-x', class: 'text-muted', label: t('ai.support.no') }
}

function menu(model: AiModelItem) {
  return [
    [{ label: t('ai.model.check'), icon: 'i-lucide-flask-conical', onSelect: () => runCheck(model.id) }],
    features.value.filter(f => model.features[f]?.source !== 'connection').map(f => ({
      label: t(`ai.features.${f}`),
      icon: 'i-lucide-sliders-horizontal',
      children: (['auto', 'yes', 'no'] as const).map(v => ({
        label: t(`ai.model.override.${v}`),
        type: 'checkbox' as const,
        checked: override(model, f) === v,
        onSelect: () => setOverride(model.id, f, v),
      })),
    })),
  ]
}

function override(model: AiModelItem, feature: string) {
  const state = model.features[feature]
  return state?.source === 'user' ? (state.supported ? 'yes' : 'no') : 'auto'
}

async function setOverride(model: string, feature: string, value: 'auto' | 'yes' | 'no') {
  try {
    await setFeatures(model, { [feature]: value === 'auto' ? null : value === 'yes' })
  }
  catch (e) {
    toast.add({ title: t('ai.model.saveError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

async function runCheck(model: string) {
  checking.value = model
  try {
    await check(model)
    toast.add({ title: t('ai.model.checkDone', { model }), color: 'success', icon: 'i-lucide-circle-check' })
  }
  catch (e) {
    toast.add({ title: t('ai.model.checkError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    checking.value = null
  }
}
</script>

<template>
  <div class="space-y-3" data-testid="connection-models">
    <div class="flex flex-wrap items-center gap-2">
      <UInput v-model="query" icon="i-lucide-search" size="sm" :placeholder="t('ai.model.search')" :aria-label="t('ai.model.search')" class="w-64 max-w-full" />
      <span class="flex-1 text-meta" :class="catalog?.error ? 'text-warning' : 'text-muted'" :title="catalog?.error ?? undefined">
        <template v-if="catalog?.error && catalog.fetchedAt">{{ t('ai.model.stale', { time: formatRelative(catalog.fetchedAt) }) }}</template>
        <template v-else-if="catalog?.error">{{ t('ai.model.listError') }}</template>
        <template v-else-if="catalog && !catalog.canList">{{ t('ai.model.cannotList') }}</template>
        <template v-else-if="catalog?.fetchedAt">{{ t('ai.model.listed', { n: catalog.models.filter(m => m.listed).length, time: formatRelative(catalog.fetchedAt) }) }}</template>
        <template v-else>{{ t('ai.model.neverListed') }}</template>
      </span>
      <UButton v-if="catalog?.canList !== false" size="sm" color="neutral" variant="outline" icon="i-lucide-refresh-cw" :loading="loading" :label="t('ai.model.refresh')" data-testid="connection-models-refresh" @click="reload" />
    </div>
    <div v-if="rows.length" class="border border-default rounded-lg overflow-x-auto">
      <table class="w-full text-sm">
        <thead class="text-muted text-meta bg-muted">
          <tr class="border-b border-default">
            <th class="text-start font-medium px-3 py-2">
              {{ t('ai.model.model') }}
            </th>
            <th class="text-end font-medium px-3 py-2 hidden sm:table-cell">
              {{ t('ai.model.contextColumn') }}
            </th>
            <th v-for="f in features" :key="f" class="text-center font-medium px-2 py-2 hidden md:table-cell">
              {{ t(`ai.features.${f}`) }}
            </th>
            <th class="w-10">
              <span class="sr-only">{{ t('connections.column.actions') }}</span>
            </th>
          </tr>
        </thead>
        <tbody class="divide-y divide-default">
          <tr v-for="m in shown" :key="m.id">
            <td class="px-3 py-1.5 max-w-0 w-1/2">
              <span class="block truncate text-highlighted">{{ m.name || m.id }}</span>
              <span v-if="m.name && m.name !== m.id" class="block truncate font-mono text-xs text-muted">{{ m.id }}</span>
              <span v-if="!m.listed" class="block text-meta text-muted">{{ t('ai.model.notInList') }}</span>
            </td>
            <td class="px-3 py-1.5 text-end tabular-nums text-muted hidden sm:table-cell">
              {{ m.contextTokens ? new Intl.NumberFormat(formatLocale(), { notation: 'compact' }).format(m.contextTokens) : '' }}
            </td>
            <td v-for="f in features" :key="f" class="px-2 py-1.5 text-center hidden md:table-cell" :title="t(`ai.source.${m.features[f]?.source ?? 'unknown'}`)">
              <UIcon :name="icon(m.features[f]).name" class="size-4" :class="icon(m.features[f]).class" />
              <span class="sr-only">{{ icon(m.features[f]).label }}</span>
            </td>
            <td class="px-2 py-1.5 text-end">
              <UDropdownMenu :items="menu(m)" :content="{ align: 'end' }">
                <UButton icon="i-lucide-ellipsis" size="xs" color="neutral" variant="ghost" :loading="checking === m.id" :aria-label="t('ai.model.actions', { model: m.id })" />
              </UDropdownMenu>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <p v-if="rows.length > shown.length" class="text-meta text-muted">
      {{ t('ai.model.more', rows.length - shown.length) }}
    </p>
    <p class="text-meta text-muted">
      {{ t('ai.model.legend') }}
    </p>
  </div>
</template>
