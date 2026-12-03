<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const sidebarCount = useQuarantineCount()

const items = ref<QuarantineItem[]>([])
const loading = ref(false)
const error = ref<unknown>(null)
const busy = ref<string | null>(null)
const confirming = ref<{ item: QuarantineItem, action: 'release' | 'delete' } | null>(null)
const confirmOpen = computed({
  get: () => !!confirming.value,
  set: (v) => { if (!v) confirming.value = null },
})

async function load(quiet = false) {
  if (!quiet) loading.value = true
  try {
    items.value = await api<QuarantineItem[]>('/api/v1/quarantine')
    sidebarCount.count.value = items.value.length
    error.value = null
  }
  catch (e) {
    error.value = e
  }
  finally {
    loading.value = false
  }
}

await load()
useLiveRefresh(() => load(true), { events: ['quarantine.changed'], fallback: 60_000 })

async function confirm() {
  const pending = confirming.value
  if (!pending) return
  const { item, action } = pending
  busy.value = item.fileId
  confirming.value = null
  try {
    await api(`/api/v1/quarantine/${item.fileId}${action === 'release' ? '/release' : ''}`, { method: action === 'release' ? 'POST' : 'DELETE' })
    toast.add({ title: t(action === 'release' ? 'automations.quarantine.released' : 'automations.quarantine.deleted', { name: item.name }), color: 'success', icon: 'i-lucide-check' })
  }
  catch (e) {
    toast.add({ title: t(action === 'release' ? 'automations.quarantine.releaseError' : 'automations.quarantine.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
    await load()
  }
}

async function retry(item: QuarantineItem) {
  busy.value = item.fileId
  try {
    await api(`/api/v1/workflow-runs/${item.runId}/retry`, { method: 'POST' })
    await navigateTo(`/automations/runs/${item.runId}`)
  }
  catch (e) {
    toast.add({ title: t('automations.run.retryError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    await load()
  }
  finally {
    busy.value = null
  }
}

const retryable = computed(() => items.value.filter(i => i.runRetryable))
const retryingAll = ref(false)

async function retryAll() {
  retryingAll.value = true
  let failed = 0
  for (const item of retryable.value) {
    try {
      await api(`/api/v1/workflow-runs/${item.runId}/retry`, { method: 'POST' })
    }
    catch {
      failed++
    }
  }
  retryingAll.value = false
  if (failed) toast.add({ title: t('automations.quarantine.retryAllError', failed), color: 'error', icon: 'i-lucide-circle-alert' })
  else toast.add({ title: t('automations.quarantine.retryAllDone', retryable.value.length), color: 'success', icon: 'i-lucide-rotate-cw' })
  await load()
}

function actions(item: QuarantineItem) {
  return [
    [
      { label: t('automations.quarantine.download'), icon: 'i-lucide-download', to: `/api/v1/quarantine/${item.fileId}/content`, external: true, download: item.name },
      { label: t('automations.quarantine.viewRun'), icon: 'i-lucide-list-tree', to: `/automations/runs/${item.runId}` },
    ],
    [
      { label: t('automations.quarantine.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { confirming.value = { item, action: 'delete' } } },
    ],
  ]
}
</script>

<template>
  <UDashboardPanel id="quarantine">
    <template #header>
      <UDashboardNavbar :title="t('nav.quarantine')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #right>
          <UButton
            v-if="retryable.length > 1"
            icon="i-lucide-rotate-cw"
            color="neutral"
            variant="outline"
            :loading="retryingAll"
            data-testid="quarantine-retry-all"
            @click="retryAll"
          >
            {{ t('automations.quarantine.retryAll', retryable.length) }}
          </UButton>
          <UButton icon="i-lucide-refresh-cw" color="neutral" variant="ghost" :loading="loading" :aria-label="t('common.reload')" @click="load()" />
        </template>
      </UDashboardNavbar>
    </template>

    <template #body>
      <div class="space-y-4" data-testid="quarantine">
        <p class="text-muted text-sm">
          {{ t('automations.quarantine.description') }}
          <AppDocsLink path="/automations/quarantine" class="align-baseline" />
        </p>

        <UAlert v-if="error" color="error" variant="subtle" :title="t('automations.quarantine.loadError')" :description="problemMessage(error)">
          <template #actions>
            <UButton size="xs" color="neutral" variant="outline" @click="load()">
              {{ t('common.retry') }}
            </UButton>
          </template>
        </UAlert>

        <UEmpty
          v-else-if="items.length === 0 && !loading"
          icon="i-lucide-shield-check"
          :title="t('automations.quarantine.empty')"
          :description="t('automations.quarantine.emptyHelp')"
          class="py-16"
        />

        <template v-else>
          <UAlert
            color="warning"
            variant="subtle"
            icon="i-lucide-shield-alert"
            :title="t('automations.quarantine.unresolved', items.length)"
            :description="t('automations.quarantine.unresolvedHelp')"
            data-testid="quarantine-summary"
          />

          <div class="border border-default rounded-lg overflow-x-auto">
            <table class="w-full">
              <thead class="text-muted text-meta bg-muted">
                <tr class="border-b border-default">
                  <th class="text-start font-medium px-3 py-2">
                    {{ t('automations.quarantine.column.name') }}
                  </th>
                  <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                    {{ t('automations.quarantine.column.error') }}
                  </th>
                  <th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
                    {{ t('automations.quarantine.column.quarantined') }}
                  </th>
                  <th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
                    {{ t('automations.quarantine.column.expires') }}
                  </th>
                  <th class="px-3 py-2" />
                </tr>
              </thead>
              <tbody class="divide-y divide-default">
                <tr v-for="item in items" :key="item.fileId" class="h-14" data-testid="quarantine-row">
                  <td class="px-3 py-2 max-w-0 w-1/3">
                    <p class="font-medium text-highlighted truncate" :title="item.name">
                      {{ item.name }}
                    </p>
                    <p class="text-meta text-muted truncate">
                      {{ formatBytes(item.size) }} ·
                      <NuxtLink :to="`/automations/${item.workflowId}`" class="hover:underline">{{ item.workflowName }}</NuxtLink>
                    </p>
                  </td>
                  <td class="px-3 py-2 text-sm text-muted max-w-0 w-1/3 hidden md:table-cell">
                    <p class="line-clamp-2" :title="item.errorMessage ?? undefined">
                      {{ item.errorMessage ?? item.errorCode }}
                    </p>
                  </td>
                  <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden lg:table-cell">
                    {{ formatDate(item.quarantinedAt) }}
                  </td>
                  <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden lg:table-cell">
                    {{ formatDate(item.expiresAt) }}
                  </td>
                  <td class="px-3 py-2">
                    <div class="flex items-center justify-end gap-1">
                      <UButton v-if="item.runRetryable" size="xs" color="neutral" variant="outline" icon="i-lucide-rotate-cw" :loading="busy === item.fileId" data-testid="quarantine-retry" @click="retry(item)">
                        {{ t('automations.quarantine.retry') }}
                      </UButton>
                      <UButton size="xs" color="neutral" variant="outline" icon="i-lucide-shield-check" :disabled="busy === item.fileId" data-testid="quarantine-release" @click="confirming = { item, action: 'release' }">
                        {{ t('automations.quarantine.release') }}
                      </UButton>
                      <UDropdownMenu :items="actions(item)" :content="{ align: 'end' }">
                        <UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-ellipsis" :aria-label="t('automations.more')" />
                      </UDropdownMenu>
                    </div>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </template>

        <UModal
          v-model:open="confirmOpen"
          :title="confirming ? t(`automations.quarantine.${confirming.action}Title`, { name: confirming.item.name }) : ''"
          :description="confirming ? t(`automations.quarantine.${confirming.action}Help`) : ''"
        >
          <template #footer>
            <div class="flex w-full justify-end gap-2">
              <UButton color="neutral" variant="ghost" @click="confirming = null">
                {{ t('common.cancel') }}
              </UButton>
              <UButton :color="confirming?.action === 'delete' ? 'error' : 'primary'" data-testid="quarantine-confirm" @click="confirm">
                {{ confirming ? t(`automations.quarantine.${confirming.action}`) : '' }}
              </UButton>
            </div>
          </template>
        </UModal>
      </div>
    </template>
  </UDashboardPanel>
</template>
