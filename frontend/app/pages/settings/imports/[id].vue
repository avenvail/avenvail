<script setup lang="ts">
definePageMeta({ admin: true })

const { t, te } = useI18n()
const toast = useToast()
const route = useRoute()
const id = computed(() => route.params.id as string)

const detail = ref<ImportRunDetail | null>(null)
const loadError = ref<unknown>(null)

async function load() {
  try {
    detail.value = await api<ImportRunDetail>(`/api/v1/imports/${id.value}`)
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
}
await load()

const run = computed(() => detail.value?.run ?? null)
const active = computed(() => run.value && !run.value.interrupted && (run.value.state === 'scanning' || run.value.state === 'running'))
const isPreview = computed(() => run.value?.state === 'ready')
const step = computed(() => run.value?.state === 'scanning' || run.value?.state === 'ready' ? 'preview' : 'import')
const can = (action: ImportAction) => run.value?.actions.includes(action) ?? false

const groups = computed(() => detail.value ? (isPreview.value ? previewGroups(detail.value.groups) : reportGroups(detail.value.groups)) : [])
const progress = computed(() => detail.value ? importProgress(detail.value.groups) : { total: 0, done: 0 })
const storageShort = computed(() => detail.value?.availableBytes != null && detail.value.bytesPlanned > detail.value.availableBytes)

const filter = ref<ImportGroup | null>(null)
const items = ref<ImportItemRow[]>([])
const next = ref<number | null>(null)
const itemsLoading = ref(false)

async function loadItems(more = false) {
  if (!detail.value || run.value?.state === 'scanning') return
  itemsLoading.value = true
  try {
    const query: Record<string, string | number> = { limit: 100, ...filter.value?.filter }
    if (more && next.value !== null) query.after = next.value
    const page = await api<{ items: ImportItemRow[], next: number | null }>(`/api/v1/imports/${id.value}/items`, { query })
    items.value = more ? [...items.value, ...page.items] : page.items
    next.value = page.next
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    itemsLoading.value = false
  }
}
await loadItems()

function choose(group: ImportGroup | null) {
  filter.value = filter.value?.key === group?.key ? null : group
  loadItems()
}

let timer: ReturnType<typeof setInterval> | undefined
onMounted(() => {
  timer = setInterval(async () => {
    if (!active.value) return
    const before = run.value?.state
    await load()
    if (before !== run.value?.state || !active.value) await loadItems()
  }, 2000)
})
onUnmounted(() => clearInterval(timer))

const busy = ref<ImportAction | null>(null)
const cancelOpen = ref(false)

async function act(action: ImportAction) {
  busy.value = action
  try {
    if (action === 'import_new') {
      const created = await api<ImportRunItem>(`/api/v1/imports/sources/${run.value!.sourceId}/runs`, { method: 'POST', body: {} })
      await navigateTo(`/settings/imports/${created.id}`)
      return
    }
    await api(`/api/v1/imports/${id.value}/${action.replace('_', '-')}`, { method: 'POST' })
    cancelOpen.value = false
    await load()
    await loadItems()
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

const reason = (code: string | null) => code ? (te(`imports.reasons.${code}`) ? t(`imports.reasons.${code}`) : code) : null
const runError = (code: string) => te(`imports.errors.${code}`) ? t(`imports.errors.${code}`) : code
const toneClass: Record<ImportGroup['tone'], string> = { default: 'text-highlighted', muted: 'text-muted', warning: 'text-warning', error: 'text-error' }
const percent = (done: number, total: number) => total > 0 ? Math.round(done / total * 100) : 0
</script>

<template>
  <section class="space-y-8">
    <div class="space-y-4">
      <UButton icon="i-lucide-arrow-left" color="neutral" variant="link" class="px-0" to="/settings/imports">
        {{ t('imports.back') }}
      </UButton>
      <UAlert v-if="loadError" color="error" variant="subtle" :title="t('imports.loadError')" :description="problemMessage(loadError)" />
      <template v-if="run">
        <AppSectionHeader :title="run.sourceName" :description="run.targetFolderName ? t('imports.intoFolder', { user: run.targetUserName, folder: run.targetFolderName }) : t('imports.into', { user: run.targetUserName })">
          <UBadge :color="importStateColor[run.state]" variant="subtle" data-testid="import-state">
            {{ t(`imports.states.${run.state}`) }}
          </UBadge>
        </AppSectionHeader>
        <ImportsImportSteps :step="step" />
      </template>
    </div>

    <template v-if="run && detail">
      <UAlert v-if="run.interrupted" color="warning" variant="subtle" icon="i-lucide-triangle-alert" :description="t('imports.interrupted')" />
      <UAlert v-if="run.error" :color="run.state === 'failed' ? 'error' : 'warning'" variant="subtle" icon="i-lucide-circle-alert" :title="run.state === 'failed' ? t('imports.scanError') : undefined" :description="runError(run.error)" data-testid="import-run-error" />

      <div v-if="run.state === 'scanning' && !run.interrupted" class="flex items-start gap-3 border border-default rounded-md px-4 py-3">
        <UIcon name="i-lucide-loader" class="size-4 mt-0.5 animate-spin text-muted" />
        <div>
          <p class="font-medium text-highlighted">
            {{ t('imports.scanning') }}
          </p>
          <p class="text-muted">
            {{ t('imports.scanningHelp') }}
          </p>
        </div>
      </div>

      <div v-if="run.state === 'running' || run.state === 'paused'" class="space-y-3 border border-default rounded-md px-4 py-3" data-testid="import-progress">
        <div class="flex flex-wrap justify-between gap-2 text-meta text-muted tabular-nums">
          <span>{{ t('imports.progressItems', { done: progress.done, total: progress.total }) }}</span>
          <span>{{ t('imports.progressBytes', { done: formatBytes(run.bytesDone), total: formatBytes(detail.bytesPlanned) }) }}</span>
        </div>
        <UProgress :model-value="percent(progress.done, progress.total)" :aria-label="t('imports.progressItems', { done: progress.done, total: progress.total })" />
        <div v-if="run.current?.name" class="space-y-1">
          <p class="text-meta text-muted truncate">
            {{ t('imports.copying', { name: run.current.name }) }}
            <span class="tabular-nums">· {{ t('imports.progressBytes', { done: formatBytes(run.current.bytes), total: formatBytes(run.current.size) }) }}</span>
          </p>
          <UProgress size="xs" color="neutral" :model-value="percent(run.current.bytes, run.current.size)" />
        </div>
      </div>

      <div v-if="run.state !== 'scanning'" class="space-y-3">
        <div class="flex flex-wrap items-end justify-between gap-2">
          <div>
            <h3 class="font-semibold text-highlighted">
              {{ isPreview ? t('imports.previewTitle') : t('imports.itemsTitle') }}
            </h3>
            <p v-if="isPreview" class="text-muted">
              {{ t('imports.previewHelp') }}
            </p>
          </div>
          <p v-if="isPreview" class="text-meta text-muted tabular-nums" data-testid="import-storage">
            {{ t('imports.storageNeeded', { size: formatBytes(detail.bytesPlanned) }) }}
            <template v-if="detail.availableBytes != null">
              · {{ t('imports.storageAvailable', { size: formatBytes(detail.availableBytes) }) }}
            </template>
          </p>
        </div>
        <UAlert v-if="isPreview && storageShort" color="warning" variant="subtle" icon="i-lucide-hard-drive" :description="t('imports.storageShort')" />
        <UAlert v-if="isPreview" color="neutral" variant="subtle" icon="i-lucide-workflow" :description="t('imports.workflowsNote')" />

        <ul class="grid sm:grid-cols-2 gap-2" data-testid="import-groups">
          <li v-for="g in groups" :key="g.key">
            <button
              type="button"
              class="w-full flex items-center gap-3 border rounded-md px-3 py-2.5 text-left hover:bg-elevated/50 focus-visible:outline-2 focus-visible:outline-primary"
              :class="filter?.key === g.key ? 'border-primary bg-elevated/50' : 'border-default'"
              :aria-pressed="filter?.key === g.key"
              @click="choose(g)"
            >
              <UIcon :name="g.icon" class="size-4 shrink-0" :class="toneClass[g.tone]" />
              <span class="flex-1 min-w-0 truncate">{{ t(`imports.groups.${g.key}`) }}</span>
              <span class="font-semibold tabular-nums" :class="toneClass[g.tone]">{{ g.count }}</span>
            </button>
          </li>
        </ul>
      </div>

      <div class="flex flex-wrap gap-2" data-testid="import-actions">
        <UButton v-if="can('start')" icon="i-lucide-play" :loading="busy === 'start'" data-testid="import-start" @click="act('start')">
          {{ t('imports.start') }}
        </UButton>
        <UButton v-if="can('resume')" icon="i-lucide-play" :loading="busy === 'resume'" @click="act('resume')">
          {{ t('imports.resume') }}
        </UButton>
        <UButton v-if="can('pause')" icon="i-lucide-pause" color="neutral" variant="outline" :loading="busy === 'pause'" @click="act('pause')">
          {{ t('imports.pause') }}
        </UButton>
        <UButton v-if="can('retry_failed')" icon="i-lucide-rotate-ccw" color="neutral" variant="outline" :loading="busy === 'retry_failed'" @click="act('retry_failed')">
          {{ t('imports.retryFailed') }}
        </UButton>
        <UTooltip v-if="can('import_new')" :text="t('imports.importNewHelp')">
          <UButton icon="i-lucide-refresh-cw" color="neutral" variant="outline" :loading="busy === 'import_new'" @click="act('import_new')">
            {{ t('imports.importNew') }}
          </UButton>
        </UTooltip>
        <UButton v-if="can('report')" icon="i-lucide-download" color="neutral" variant="outline" :href="`/api/v1/imports/${run.id}/report.csv`" external>
          {{ t('imports.downloadReport') }}
        </UButton>
        <UButton v-if="can('cancel')" icon="i-lucide-x" color="neutral" variant="ghost" @click="cancelOpen = true">
          {{ t('imports.cancel') }}
        </UButton>
      </div>

      <div v-if="run.state !== 'scanning'" class="space-y-3">
        <div class="flex items-center justify-between gap-2">
          <h3 class="font-semibold text-highlighted">
            {{ filter ? t(`imports.groups.${filter.key}`) : t('imports.itemsAll') }}
          </h3>
          <UButton v-if="filter" color="neutral" variant="link" size="sm" @click="choose(null)">
            {{ t('imports.itemsAll') }}
          </UButton>
        </div>
        <p v-if="items.length === 0 && !itemsLoading" class="text-muted">
          {{ t('imports.itemsEmpty') }}
        </p>
        <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="import-items">
          <li v-for="item in items" :key="item.id" class="flex items-start gap-3 px-3 py-2">
            <UIcon :name="item.kind === 'folder' ? 'i-lucide-folder' : 'i-lucide-file'" class="size-4 mt-0.5 shrink-0 text-muted" />
            <div class="min-w-0 flex-1">
              <p class="font-mono text-code text-highlighted break-all">
                {{ item.key }}
              </p>
              <p v-if="reason(item.reason)" class="text-meta text-muted">
                {{ reason(item.reason) }}
              </p>
            </div>
            <span v-if="item.kind === 'file'" class="text-meta text-muted tabular-nums shrink-0">{{ formatBytes(item.size) }}</span>
            <UBadge :color="item.state === 'failed' ? 'error' : 'neutral'" variant="subtle" size="sm" class="shrink-0">
              {{ isPreview ? t(`imports.plans.${item.plan}`) : t(`imports.itemStates.${item.state}`) }}
            </UBadge>
          </li>
        </ul>
        <UButton v-if="next !== null" color="neutral" variant="outline" size="sm" :loading="itemsLoading" @click="loadItems(true)">
          {{ t('imports.loadMore') }}
        </UButton>
      </div>
    </template>

    <UModal v-model:open="cancelOpen" :title="t('imports.cancelTitle')" :description="t('imports.cancelHelp')">
      <template #footer>
        <div class="flex justify-end gap-2 w-full">
          <UButton color="neutral" variant="outline" @click="cancelOpen = false">
            {{ t('imports.keepGoing') }}
          </UButton>
          <UButton color="error" :loading="busy === 'cancel'" @click="act('cancel')">
            {{ t('imports.cancelConfirm') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
