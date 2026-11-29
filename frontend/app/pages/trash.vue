<script setup lang="ts">
const toast = useToast()
const { refresh: refreshFolders } = useFolders()
const { t } = useI18n()

const items = ref<TrashItem[]>([])
const nextCursor = ref<string | null>(null)
const count = ref(0)
const totalSize = ref(0)
const retentionDays = ref(0)
const loading = ref(false)
const loadingMore = ref(false)
const error = ref<unknown>(null)
const busy = ref<string | null>(null)

function apply(page: TrashPage) {
  count.value = page.count
  totalSize.value = page.totalSize
  retentionDays.value = page.retentionDays
  nextCursor.value = page.nextCursor
}

async function load() {
  loading.value = true
  try {
    const page = await api<TrashPage>('/api/v1/trash')
    items.value = page.items
    apply(page)
    error.value = null
  }
  catch (e) {
    error.value = e
  }
  finally {
    loading.value = false
  }
}

async function loadMore() {
  if (!nextCursor.value) return
  loadingMore.value = true
  try {
    const page = await api<TrashPage>('/api/v1/trash', { query: { cursor: nextCursor.value } })
    const seen = new Set(items.value.map(i => i.id))
    items.value.push(...page.items.filter(i => !seen.has(i.id)))
    apply(page)
  }
  catch (e) {
    toast.add({ title: t('trash.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    loadingMore.value = false
  }
}

await load()

function drop(item: TrashItem) {
  items.value = items.value.filter(i => i.id !== item.id)
  count.value = Math.max(0, count.value - 1)
  totalSize.value = Math.max(0, totalSize.value - item.size)
}

async function restore(item: TrashItem) {
  busy.value = item.id
  try {
    await api(`/api/v1/trash/${item.id}/restore`, { method: 'POST' })
    drop(item)
    const folder = item.kind === 'folder'
    if (folder) await refreshFolders().catch(() => {})
    toast.add({
      title: t(folder ? 'trash.folderRestored' : 'trash.restored'),
      description: t(folder ? 'trash.folderRestoredHelp' : 'trash.restoredHelp'),
      color: 'success',
      icon: 'i-lucide-check',
      actions: [{ label: t('trash.open'), color: 'neutral', variant: 'outline', to: { path: '/', query: folder ? { folder: item.id } : { file: item.id } } }],
    })
  }
  catch (e) {
    toast.add({ title: t('trash.restoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

const deleting = ref<TrashItem | null>(null)
const deleteOpen = computed({
  get: () => !!deleting.value,
  set: (v) => { if (!v) deleting.value = null },
})

async function remove() {
  const item = deleting.value
  if (!item) return
  busy.value = item.id
  try {
    await api(`/api/v1/trash/${item.id}`, { method: 'DELETE' })
    drop(item)
    toast.add({ title: t('trash.deleted'), description: item.name, color: 'success', icon: 'i-lucide-check' })
  }
  catch (e) {
    toast.add({ title: t('trash.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
    deleting.value = null
  }
}

const emptyOpen = ref(false)
const emptying = ref(false)

async function empty() {
  emptying.value = true
  try {
    await api('/api/v1/trash', { method: 'DELETE' })
    emptyOpen.value = false
    toast.add({ title: t('trash.emptied'), color: 'success', icon: 'i-lucide-check' })
    await load()
  }
  catch (e) {
    toast.add({ title: t('trash.emptyError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    emptying.value = false
  }
}
</script>

<template>
  <UDashboardPanel id="trash">
    <template #header>
      <UDashboardNavbar :title="t('nav.trash')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #right>
          <UButton v-if="count > 0" icon="i-lucide-trash-2" color="error" variant="outline" @click="emptyOpen = true">
            {{ t('trash.emptyTrash') }}
          </UButton>
        </template>
      </UDashboardNavbar>
    </template>

    <template #body>
      <div class="max-w-2xl space-y-1">
        <p v-if="count > 0" class="text-highlighted font-medium tabular-nums" data-testid="trash-summary">
          {{ t('trash.summary', { n: count, size: formatBytes(totalSize) }, count) }}
        </p>
        <p class="text-muted">
          {{ retentionDays ? t('trash.intro', { days: retentionDays }, retentionDays) : t('trash.introOff') }}
        </p>
      </div>

      <UAlert v-if="error" color="error" variant="subtle" :title="t('trash.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <UEmpty
        v-else-if="items.length === 0 && !loading"
        icon="i-lucide-trash-2"
        :title="t('trash.empty')"
        :description="t('trash.emptyHelp')"
        :actions="[{ label: t('nav.files'), icon: 'i-lucide-files', color: 'neutral', variant: 'outline', to: '/' }]"
        class="py-16"
      />

      <div v-else class="border border-default rounded-lg overflow-x-auto">
        <table class="w-full" data-testid="trash-items">
          <thead class="text-muted text-meta bg-muted">
            <tr class="border-b border-default">
              <th class="text-start font-medium px-3 py-2">
                {{ t('trash.column.file') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('trash.column.deleted') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('trash.column.purge') }}
              </th>
              <th class="text-end font-medium px-3 py-2 hidden lg:table-cell">
                {{ t('trash.column.size') }}
              </th>
              <th class="px-3 py-2">
                <span class="sr-only">{{ t('trash.column.actions') }}</span>
              </th>
            </tr>
          </thead>
          <tbody class="divide-y divide-default">
            <tr v-for="item in items" :key="item.id" class="h-14">
              <td class="px-3 py-2 max-w-0 w-1/2">
                <div class="flex items-center gap-2 min-w-0">
                  <UIcon :name="item.kind === 'folder' ? 'i-lucide-folder' : fileIcon(item.mimeType ?? '')" class="size-4 shrink-0 text-muted" />
                  <span class="truncate" :title="item.name">{{ item.name }}</span>
                </div>
                <p v-if="item.kind === 'folder'" class="text-meta text-muted ps-6">
                  {{ t('trash.folderContents', { n: item.fileCount, size: formatBytes(item.size) }, item.fileCount) }}
                </p>
                <p v-if="item.revokedShares" class="text-meta text-muted ps-6 flex items-center gap-1">
                  <UIcon name="i-lucide-link-2-off" class="size-3.5 shrink-0" />
                  {{ t('trash.revokedLinks', item.revokedShares) }}
                </p>
              </td>
              <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
                {{ formatDate(item.trashedAt) }}
              </td>
              <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums hidden md:table-cell">
                {{ formatDate(item.purgeAt) }}
              </td>
              <td class="px-3 py-2 text-muted whitespace-nowrap tabular-nums text-end hidden lg:table-cell">
                {{ formatBytes(item.size) }}
              </td>
              <td class="px-3 py-2">
                <div class="flex justify-end gap-1">
                  <UButton
                    icon="i-lucide-undo-2"
                    size="sm"
                    color="neutral"
                    variant="outline"
                    :loading="busy === item.id"
                    :aria-label="t('trash.restoreFor', { name: item.name })"
                    @click="restore(item)"
                  >
                    <span class="hidden sm:inline">{{ t('trash.restore') }}</span>
                  </UButton>
                  <UButton
                    icon="i-lucide-trash-2"
                    size="sm"
                    color="error"
                    variant="ghost"
                    :disabled="busy === item.id"
                    :aria-label="t('trash.deleteFor', { name: item.name })"
                    @click="deleting = item"
                  />
                </div>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <div v-if="nextCursor && !error" class="flex justify-center">
        <UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
          {{ t('files.loadMore') }}
        </UButton>
      </div>

      <UModal v-model:open="deleteOpen" :title="t('trash.deleteTitle')">
        <template #body>
          <i18n-t keypath="trash.deleteBody" tag="p" class="text-sm">
            <template #name>
              <strong class="break-all">{{ deleting?.name }}</strong>
            </template>
          </i18n-t>
        </template>
        <template #footer>
          <div class="flex w-full justify-end gap-2">
            <UButton color="neutral" variant="ghost" @click="deleting = null">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" :loading="!!deleting && busy === deleting.id" @click="remove">
              {{ t('trash.deleteForever') }}
            </UButton>
          </div>
        </template>
      </UModal>

      <UModal v-model:open="emptyOpen" :title="t('trash.emptyTitle')">
        <template #body>
          <p class="text-sm">
            {{ t('trash.emptyBody', { n: count }, count) }}
          </p>
        </template>
        <template #footer>
          <div class="flex w-full justify-end gap-2">
            <UButton color="neutral" variant="ghost" @click="emptyOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" :loading="emptying" @click="empty">
              {{ t('trash.emptyTrash') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>
</template>
