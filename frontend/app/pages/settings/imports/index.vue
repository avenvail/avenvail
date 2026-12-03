<script setup lang="ts">
definePageMeta({ admin: true })

const { t, te } = useI18n()

const runs = ref<ImportRunItem[]>([])
const loadError = ref<unknown>(null)
const loaded = ref(false)

async function load() {
  try {
    runs.value = await api<ImportRunItem[]>('/api/v1/imports')
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
  finally {
    loaded.value = true
  }
}
await load()

let timer: ReturnType<typeof setInterval> | undefined
onMounted(() => {
  timer = setInterval(() => {
    if (runs.value.some(r => r.state === 'scanning' || r.state === 'running')) load()
  }, 3000)
})
onUnmounted(() => clearInterval(timer))

const kindName = (kind: string) => te(`imports.kinds.${kind}.name`) ? t(`imports.kinds.${kind}.name`) : kind
</script>

<template>
  <section class="space-y-8">
    <AppSectionHeader :title="t('imports.title')" :description="t('imports.intro')">
      <UButton icon="i-lucide-plus" to="/settings/imports/new" data-testid="new-import">
        {{ t('imports.newImport') }}
      </UButton>
    </AppSectionHeader>

    <UAlert v-if="loadError" color="error" variant="subtle" :title="t('imports.loadError')" :description="problemMessage(loadError)" />

    <div v-if="loaded && !loadError" class="space-y-3">
      <h3 class="font-semibold text-highlighted">
        {{ t('imports.historyTitle') }}
      </h3>
      <UEmpty v-if="runs.length === 0" icon="i-lucide-import" :title="t('imports.emptyTitle')" :description="t('imports.emptyDescription')" />
      <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="import-runs">
        <li v-for="run in runs" :key="run.id">
          <NuxtLink :to="`/settings/imports/${run.id}`" class="flex items-start gap-3 px-3 py-2.5 hover:bg-elevated/50 focus-visible:outline-2 focus-visible:outline-primary rounded-md">
            <UIcon name="i-lucide-folder-input" class="size-4 mt-0.5 shrink-0 text-muted" />
            <div class="min-w-0 flex-1">
              <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
                <span class="font-medium text-highlighted truncate">{{ run.sourceName }}</span>
                <UBadge :color="importStateColor[run.state]" variant="subtle" size="sm">
                  {{ t(`imports.states.${run.state}`) }}
                </UBadge>
              </div>
              <p class="text-meta text-muted">
                {{ kindName(run.sourceKind) }} ·
                {{ run.targetFolderName ? t('imports.intoFolder', { user: run.targetUserName, folder: run.targetFolderName }) : t('imports.into', { user: run.targetUserName }) }} ·
                <span class="tabular-nums">{{ formatDate(run.createdAt) }}</span>
              </p>
            </div>
            <UIcon name="i-lucide-chevron-right" class="size-4 mt-0.5 shrink-0 text-dimmed" />
          </NuxtLink>
        </li>
      </ul>
    </div>
  </section>
</template>
