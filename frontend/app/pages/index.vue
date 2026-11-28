<script setup lang="ts">
const route = useRoute()
const router = useRouter()
const toast = useToast()
const { t } = useI18n()

const sortOptions = computed(() => ['newest', 'oldest', 'name', 'size'].map(value => ({ label: t(`files.sort.${value}`), value })))
const typeOptions = computed(() => ['all', 'image', 'video', 'audio', 'document'].map(value => ({ label: t(`files.type.${value}`), value })))

function queryParam(name: string, allowed: Ref<{ value: string }[]>, fallback: string) {
  return computed({
    get: () => allowed.value.some(o => o.value === route.query[name]) ? String(route.query[name]) : fallback,
    set: v => router.replace({ query: { ...route.query, [name]: v === fallback ? undefined : v } }),
  })
}
const sort = queryParam('sort', sortOptions, 'newest')
const type = queryParam('type', typeOptions, 'all')
const search = ref(typeof route.query.q === 'string' ? route.query.q : '')
const q = ref(search.value.trim())
let searchTimer: ReturnType<typeof setTimeout> | undefined
watch(search, (v) => {
  clearTimeout(searchTimer)
  searchTimer = setTimeout(() => {
    q.value = v.trim()
    router.replace({ query: { ...route.query, q: q.value || undefined } })
  }, 250)
})

const view = ref<'grid' | 'list'>('grid')
onMounted(() => {
  try {
    if (localStorage.getItem('tessra.files.view') === 'list') view.value = 'list'
  }
  catch { /* storage unavailable */ }
})
watch(view, (v) => {
  try {
    localStorage.setItem('tessra.files.view', v)
  }
  catch { /* storage unavailable */ }
})

const files = ref<FileItem[]>([])
const nextCursor = ref<string | null>(null)
const loading = ref(false)
const loadingMore = ref(false)
const error = ref<unknown>(null)
let requestSeq = 0

function params(cursor?: string) {
  return {
    q: q.value || undefined,
    sort: sort.value === 'newest' ? undefined : sort.value,
    type: type.value === 'all' ? undefined : type.value,
    cursor,
  }
}

async function load() {
  const seq = ++requestSeq
  loading.value = true
  try {
    const page = await api<FilePage>('/api/v1/files', { query: params() })
    if (seq !== requestSeq) return
    files.value = page.items
    nextCursor.value = page.nextCursor
    error.value = null
  }
  catch (e) {
    if (seq === requestSeq) error.value = e
  }
  finally {
    if (seq === requestSeq) loading.value = false
  }
}

async function loadMore() {
  if (!nextCursor.value) return
  const seq = requestSeq
  loadingMore.value = true
  try {
    const page = await api<FilePage>('/api/v1/files', { query: params(nextCursor.value) })
    if (seq !== requestSeq) return
    const seen = new Set(files.value.map(f => f.id))
    files.value.push(...page.items.filter(f => !seen.has(f.id)))
    nextCursor.value = page.nextCursor
  }
  catch (e) {
    toast.add({ title: t('files.loadMoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    loadingMore.value = false
  }
}

watch([q, sort, type], load)
await load()

const filtered = computed(() => !!q.value || type.value !== 'all')

const uploads = useUploads(() => load())
const picker = ref<HTMLInputElement>()

function onPick(event: Event) {
  const input = event.target as HTMLInputElement
  if (input.files) uploads.add(Array.from(input.files))
  input.value = ''
}

const dragging = ref(false)
let dragDepth = 0
const hasFiles = (e: DragEvent) => e.dataTransfer?.types.includes('Files') ?? false

function onDragEnter(e: DragEvent) {
  if (!hasFiles(e)) return
  dragDepth++
  dragging.value = true
}
function onDragLeave(e: DragEvent) {
  if (!hasFiles(e)) return
  dragDepth = Math.max(0, dragDepth - 1)
  if (dragDepth === 0) dragging.value = false
}
function onDrop(e: DragEvent) {
  dragDepth = 0
  dragging.value = false
  if (e.dataTransfer?.files.length) uploads.add(Array.from(e.dataTransfer.files))
}

function onPaste(e: ClipboardEvent) {
  const target = e.target as HTMLElement | null
  if (target?.closest('input, textarea, [contenteditable="true"]')) return
  if (e.clipboardData?.files.length) uploads.add(Array.from(e.clipboardData.files))
}
onMounted(() => window.addEventListener('paste', onPaste))
onBeforeUnmount(() => window.removeEventListener('paste', onPaste))

const selectedId = computed({
  get: () => typeof route.query.file === 'string' ? route.query.file : null,
  set: v => router.replace({ query: { ...route.query, file: v ?? undefined } }),
})
const wide = ref(false)
let wideQuery: MediaQueryList | undefined
const onWide = () => { wide.value = !!wideQuery?.matches }
onMounted(() => {
  wideQuery = window.matchMedia('(min-width: 1280px)')
  onWide()
  wideQuery.addEventListener('change', onWide)
})
onBeforeUnmount(() => wideQuery?.removeEventListener('change', onWide))

const detailOpen = computed({
  get: () => !wide.value && !!selectedId.value,
  set: (v) => { if (!v) selectedId.value = null },
})

function onChanged(detail: FileDetail) {
  const item = files.value.find(f => f.id === detail.id)
  if (!item) return
  item.name = detail.name
  item.revision = detail.revision
  item.shareUrl = detail.shares.find(s => s.active)?.url ?? null
}

function onDeleted(file: FileDetail, trashed: boolean) {
  files.value = files.value.filter(f => f.id !== file.id)
  selectedId.value = null
  toast.add({
    title: t(trashed ? 'files.trashed' : 'files.deleted'),
    description: file.name,
    color: 'success',
    icon: 'i-lucide-check',
    actions: trashed ? [{ label: t('files.undo'), color: 'neutral', variant: 'outline', onClick: () => { restore(file.id) } }] : undefined,
  })
}

async function restore(id: string) {
  try {
    await api(`/api/v1/trash/${id}/restore`, { method: 'POST' })
    toast.add({ title: t('trash.restored'), description: t('trash.restoredHelp'), color: 'success', icon: 'i-lucide-check' })
    await load()
  }
  catch (e) {
    toast.add({ title: t('files.restoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const isImage = (f: FileItem) => /^image\/(png|jpeg|gif|webp|avif)$/.test(f.mimeType)


function clearFilters() {
  search.value = ''
  q.value = ''
  router.replace({ query: { ...route.query, q: undefined, type: undefined } })
}
</script>

<template>
  <UDashboardPanel
    id="files"
    :ui="{ body: uploads.jobs.value.length ? 'pb-40 sm:pb-40' : undefined }"
    @dragenter.prevent="onDragEnter"
    @dragover.prevent
    @dragleave="onDragLeave"
    @drop.prevent="onDrop"
  >
    <template #header>
      <UDashboardNavbar :title="t('files.title')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #right>
          <input ref="picker" type="file" multiple class="hidden" data-testid="file-input" @change="onPick">
          <UButton icon="i-lucide-upload" @click="picker?.click()">
            {{ t('files.upload') }}
          </UButton>
        </template>
      </UDashboardNavbar>

      <UDashboardToolbar>
        <div class="flex flex-wrap items-center gap-2 w-full py-1">
          <UInput v-model="search" icon="i-lucide-search" :placeholder="t('files.searchPlaceholder')" :aria-label="t('files.searchLabel')" class="flex-1 min-w-48" />
          <USelect v-model="type" :items="typeOptions" :aria-label="t('files.typeLabel')" class="w-36" />
          <USelect v-model="sort" :items="sortOptions" :aria-label="t('files.sortLabel')" class="w-32" />
          <div class="flex rounded-md border border-default p-0.5 gap-0.5" role="group" :aria-label="t('files.viewLabel')">
            <UButton
              icon="i-lucide-layout-grid" size="sm" :variant="view === 'grid' ? 'soft' : 'ghost'" color="neutral"
              :aria-label="t('files.gridView')" :aria-pressed="view === 'grid'" @click="view = 'grid'"
            />
            <UButton
              icon="i-lucide-list" size="sm" :variant="view === 'list' ? 'soft' : 'ghost'" color="neutral"
              :aria-label="t('files.listView')" :aria-pressed="view === 'list'" @click="view = 'list'"
            />
          </div>
        </div>
      </UDashboardToolbar>
    </template>

    <template #body>
      <UAlert v-if="error" color="error" variant="subtle" :title="t('files.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <template v-else-if="files.length === 0 && !loading">
        <UEmpty
          v-if="filtered"
          icon="i-lucide-search-x"
          :title="t('files.noMatches')"
          :actions="[{ label: t('files.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]"
          class="py-16"
        />
        <UEmpty
          v-else
          icon="i-lucide-files"
          :title="t('files.emptyTitle')"
          :description="t('files.emptyDescription')"
          :actions="[
            { label: t('files.chooseFiles'), icon: 'i-lucide-upload', onClick: () => picker?.click() },
            { label: t('files.emptyLink'), icon: 'i-lucide-camera', color: 'neutral', variant: 'outline', to: '/settings/sharex' },
          ]"
          class="py-16"
        />
      </template>

      <ul v-else-if="view === 'grid'" class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,minmax(180px,1fr))]" data-testid="file-list">
        <li v-for="f in files" :key="f.id">
          <button
            type="button" class="w-full text-start rounded-lg border overflow-hidden bg-default focus-visible:outline-3"
            :class="selectedId === f.id ? 'border-primary ring-1 ring-primary' : 'border-default hover:border-accented'"
            :aria-current="selectedId === f.id || undefined"
            @click="selectedId = f.id"
          >
            <div class="aspect-[4/3] bg-elevated grid place-items-center">
              <img v-if="isImage(f)" :src="f.contentUrl" alt="" loading="lazy" class="h-full w-full object-contain">
              <UIcon v-else :name="fileIcon(f.mimeType)" class="size-10 text-dimmed" />
            </div>
            <div class="px-3 py-2 flex items-center gap-2 border-t border-default">
              <div class="min-w-0 flex-1">
                <p class="truncate text-default" :title="f.name">
                  {{ f.name }}
                </p>
                <p class="text-meta text-muted tabular-nums">
                  {{ formatBytes(f.size) }}
                </p>
              </div>
              <UIcon
                :name="accessStatus[f.shareUrl ? 'shared' : 'private'].icon" class="size-4 shrink-0 text-muted"
                :aria-label="t(f.shareUrl ? 'files.shared' : 'files.private')" role="img"
              />
            </div>
          </button>
        </li>
      </ul>

      <div v-else class="border border-default rounded-md overflow-x-auto">
        <table class="w-full" data-testid="file-list">
          <thead class="text-muted text-meta text-start bg-muted">
            <tr class="border-b border-default">
              <th class="text-start font-medium px-3 py-2">
                {{ t('files.column.name') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden sm:table-cell">
                {{ t('files.column.type') }}
              </th>
              <th class="text-end font-medium px-3 py-2">
                {{ t('files.column.size') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('files.column.uploaded') }}
              </th>
              <th class="text-start font-medium px-3 py-2">
                {{ t('files.column.access') }}
              </th>
            </tr>
          </thead>
          <tbody class="divide-y divide-default">
            <tr v-for="f in files" :key="f.id" class="h-12 cursor-pointer" :class="selectedId === f.id ? 'bg-elevated' : 'hover:bg-elevated/50'" :aria-current="selectedId === f.id || undefined" @click="selectedId = f.id">
              <td class="px-3 py-2 max-w-0 w-1/2">
                <button type="button" class="flex items-center gap-2 min-w-0 w-full text-start" @click.stop="selectedId = f.id">
                  <UIcon :name="fileIcon(f.mimeType)" class="size-4 shrink-0 text-muted" />
                  <span class="truncate" :title="f.name">{{ f.name }}</span>
                </button>
              </td>
              <td class="px-3 py-2 text-muted hidden sm:table-cell truncate max-w-48">
                {{ f.mimeType }}
              </td>
              <td class="px-3 py-2 text-end tabular-nums whitespace-nowrap">
                {{ formatBytes(f.size) }}
              </td>
              <td class="px-3 py-2 text-muted hidden md:table-cell whitespace-nowrap tabular-nums">
                {{ formatDate(f.createdAt) }}
              </td>
              <td class="px-3 py-2">
                <UBadge size="sm" color="neutral" variant="subtle" :icon="accessStatus[f.shareUrl ? 'shared' : 'private'].icon">
                  {{ f.shareUrl ? t('files.shared') : t('files.private') }}
                </UBadge>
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

      <div
        v-if="dragging"
        class="fixed inset-0 z-50 grid place-items-center bg-default/80 border-2 border-dashed border-primary pointer-events-none"
      >
        <p class="text-section text-highlighted">
          {{ t('files.dropToUpload') }}
        </p>
      </div>

      <USlideover v-model:open="detailOpen" :title="t('files.detailsTitle')" :ui="{ content: 'max-w-lg' }">
        <template #body>
          <FileDetail v-if="selectedId" :id="selectedId" @changed="onChanged" @deleted="onDeleted" />
        </template>
      </USlideover>

      <FilesUploadQueue :uploads="uploads" @open="selectedId = $event" />
    </template>
  </UDashboardPanel>

  <UDashboardPanel
    v-if="wide && selectedId"
    id="file-inspector"
    :default-size="24"
    :min-size="20"
    :max-size="36"
    resizable
    :ui="{ body: 'sm:p-5' }"
  >
    <template #header>
      <UDashboardNavbar :title="t('files.detailsTitle')">
        <template #right>
          <UButton icon="i-lucide-x" color="neutral" variant="ghost" :aria-label="t('files.closeDetails')" @click="selectedId = null" />
        </template>
      </UDashboardNavbar>
    </template>
    <template #body>
      <FileDetail :id="selectedId" @changed="onChanged" @deleted="onDeleted" />
    </template>
  </UDashboardPanel>
</template>
