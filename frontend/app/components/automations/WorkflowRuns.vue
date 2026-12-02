<script setup lang="ts">
const props = defineProps<{ workflowId: string }>()
const { t } = useI18n()

type RunFilter = 'all' | 'open' | 'failed' | 'succeeded'
const filterModel = defineModel<string>('filter', { default: 'all' })
const filter = computed<RunFilter>({
  get: () => (['open', 'failed', 'succeeded'] as string[]).includes(filterModel.value) ? filterModel.value as RunFilter : 'all',
  set: (value) => { filterModel.value = value },
})
const filters = computed(() => (['all', 'open', 'failed', 'succeeded'] as const).map(value => ({ label: t(`automations.runs.filter.${value}`), value })))
const items = ref<RunItem[]>([])
const loading = ref(false)
const error = ref<unknown>(null)

async function load() {
  loading.value = true
  try {
    const state = filter.value === 'failed' ? 'failed' : filter.value === 'succeeded' ? 'succeeded' : undefined
    const result = await api<{ items: RunItem[] }>(`/api/v1/workflows/${props.workflowId}/runs`, { query: { state, limit: 100 } })
    items.value = filter.value === 'open' ? result.items.filter(r => openRunStates.includes(r.state)) : result.items
    error.value = null
  }
  catch (e) {
    error.value = e
  }
  finally {
    loading.value = false
  }
}

watch(filter, load)
await load()
</script>

<template>
  <div class="space-y-4">
    <div class="flex items-center justify-between gap-2">
      <UTabs v-model="filter" :items="filters" :content="false" variant="pill" size="xs" :aria-label="t('automations.runs.filterLabel')" />
      <UButton icon="i-lucide-refresh-cw" size="sm" color="neutral" variant="ghost" :loading="loading" :aria-label="t('common.reload')" @click="load" />
    </div>

    <UAlert v-if="error" color="error" variant="subtle" :title="t('automations.runs.loadError')" :description="problemMessage(error)" />

    <UEmpty
      v-else-if="items.length === 0 && !loading"
      icon="i-lucide-history"
      :title="t('automations.runs.empty')"
      :description="t('automations.runs.emptyHelp')"
      class="py-16"
    />

    <div v-else class="border border-default rounded-lg overflow-x-auto">
      <table class="w-full" data-testid="run-list">
        <thead class="text-muted text-meta bg-muted">
          <tr class="border-b border-default">
            <th class="text-start font-medium px-3 py-2">
              {{ t('automations.runs.column.state') }}
            </th>
            <th class="text-start font-medium px-3 py-2">
              {{ t('automations.runs.column.file') }}
            </th>
            <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
              {{ t('automations.runs.column.started') }}
            </th>
          </tr>
        </thead>
        <tbody class="divide-y divide-default">
          <tr v-for="run in items" :key="run.id" class="h-12" data-testid="run-row">
            <td class="px-3 py-2 whitespace-nowrap">
              <NuxtLink :to="`/automations/runs/${run.id}`" class="inline-flex items-center gap-1.5 hover:underline">
                <UIcon :name="runStatus[run.state].icon" class="size-4" :class="statusText[runStatus[run.state].color]" />
                {{ t(`automations.runStates.${run.state}`) }}
              </NuxtLink>
              <UBadge v-if="run.test" color="neutral" variant="subtle" size="sm" class="ms-2">
                {{ t('automations.test.badge') }}
              </UBadge>
            </td>
            <td class="px-3 py-2 max-w-0 w-1/2 truncate text-muted">
              {{ run.subjectFileId ? run.subjectFileName ?? t('automations.runs.fileGone') : '' }}
            </td>
            <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
              {{ formatDate(run.createdAt) }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </div>
</template>
