<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'

const route = useRoute()
const router = useRouter()
const toast = useToast()
const { t } = useI18n()

function stored(key: string) {
  try {
    return localStorage.getItem(key)
  }
  catch {
    return null
  }
}
function remember(key: string, value: string) {
  try {
    localStorage.setItem(key, value)
  }
  catch { /* storage unavailable */ }
}

const sortValues = ['newest', 'oldest', 'name-asc', 'name-desc', 'size-asc', 'size-desc']
const typeValues = ['image', 'video', 'audio', 'document', 'text', 'archive', 'other']
const sortOptions = computed(() => sortValues.map(value => ({ label: t(`files.sort.${value}`), value })))
const typeOptions = computed(() => ['all', ...typeValues].map(value => ({ label: t(`files.type.${value}`), value })))
const matchOptions = computed(() => ['all', 'any'].map(value => ({ label: t(`files.tagMatch.${value}`), value })))

const sort = ref(sortValues.find(v => v === stored('tessra.files.sort')) ?? 'newest')
const view = ref<'grid' | 'list'>(stored('tessra.files.view') === 'list' ? 'list' : 'grid')
watch(sort, v => remember('tessra.files.sort', v))
watch(view, v => remember('tessra.files.view', v))

const { refresh: refreshFolders, create: createFolder, children, path, subtree, byId } = useFolders()
const { tags: allTags, loaded: tagsLoaded, byId: tagsById, refresh: refreshTags } = useTags()

const folderId = computed(() => typeof route.query.folder === 'string' ? route.query.folder : null)
const currentFolder = computed(() => folderId.value ? byId.value.get(folderId.value) ?? null : null)
const breadcrumb = computed(() => [
  { label: t('files.title'), icon: 'i-lucide-files', to: { path: '/' } },
  ...path(folderId.value).map(f => ({ label: f.name, to: { path: '/', query: { folder: f.id } } })),
])

const q = computed(() => typeof route.query.q === 'string' ? route.query.q.trim() : '')
const type = computed(() => typeValues.find(v => v === route.query.type) ?? 'all')
const tagIds = computed(() => {
  const raw = route.query.tag
  const list = (Array.isArray(raw) ? raw : [raw]).filter((v): v is string => typeof v === 'string' && v.length > 0)
  return [...new Set(tagsLoaded.value ? list.filter(id => tagsById.value.has(id)) : list)]
})
const tagMatch = computed(() => route.query.match === 'any' && tagIds.value.length > 1 ? 'any' : 'all')
const includeSubfolders = computed(() => route.query.recursive !== 'false')
const filtered = computed(() => !!q.value || type.value !== 'all' || tagIds.value.length > 0)
const recursive = computed(() => !!folderId.value && filtered.value && includeSubfolders.value)
const selectedTags = computed(() => tagIds.value.map(id => tagsById.value.get(id)).filter((tag): tag is Tag => !!tag))

type QueryPatch = Record<string, string | string[] | undefined>
function setFilters(patch: QueryPatch, replace = false) {
  const query: QueryPatch = { ...route.query as QueryPatch, ...patch }
  for (const key of Object.keys(query)) {
    const value = query[key]
    if (value === undefined || value === '' || (Array.isArray(value) && !value.length)) delete query[key]
  }
  if (!Array.isArray(query.tag) || query.tag.length < 2) delete query.match
  return replace ? router.replace({ query }) : router.push({ query })
}

const search = ref(q.value)
let searchTimer: ReturnType<typeof setTimeout> | undefined
watch(search, (v) => {
  clearTimeout(searchTimer)
  searchTimer = setTimeout(() => {
    if (v.trim() !== q.value) setFilters({ q: v.trim() || undefined }, true)
  }, 250)
})
watch(q, (v) => {
  if (v !== search.value.trim()) {
    clearTimeout(searchTimer)
    search.value = v
  }
})

const typeFilter = computed({
  get: () => type.value,
  set: v => setFilters({ type: v === 'all' ? undefined : v }),
})
const tagFilter = computed({
  get: () => tagIds.value,
  set: (v: string[]) => setFilters({ tag: v, match: tagMatch.value === 'any' ? 'any' : undefined }),
})
const tagMatchFilter = computed({
  get: () => tagMatch.value,
  set: v => setFilters({ match: v === 'any' ? 'any' : undefined }),
})
const includeSubfoldersFilter = computed({
  get: () => includeSubfolders.value,
  set: (v: boolean | 'indeterminate') => setFilters({ recursive: v === false ? 'false' : undefined }),
})
const tagSummary = computed(() => tagIds.value.length > 1
  ? t('files.tagsSelected', { n: tagIds.value.length })
  : selectedTags.value[0]?.name ?? t('files.allTags'))
const tagItems = computed(() => allTags.value.map(tag => ({ label: tag.name, value: tag.id })))

function removeTag(id: string) {
  tagFilter.value = tagIds.value.filter(t => t !== id)
}

function clearFilters() {
  clearTimeout(searchTimer)
  search.value = ''
  setFilters({ q: undefined, type: undefined, tag: undefined, match: undefined, recursive: undefined })
}

const files = ref<FileItem[]>([])
const nextCursor = ref<string | null>(null)
const total = ref<number | null>(null)
const loading = ref(false)
const loadingMore = ref(false)
const error = ref<unknown>(null)
let requestSeq = 0
let controller: AbortController | undefined

function params(cursor?: string) {
  return {
    q: q.value || undefined,
    sort: sort.value === 'newest' ? undefined : sort.value,
    type: type.value === 'all' ? undefined : type.value,
    folder: folderId.value ?? undefined,
    recursive: recursive.value ? 'true' : undefined,
    tag: tagIds.value.length ? tagIds.value : undefined,
    match: tagMatch.value === 'any' ? 'any' : undefined,
    cursor,
  }
}

async function load() {
  const seq = ++requestSeq
  controller?.abort()
  controller = new AbortController()
  loading.value = true
  try {
    const page = await api<FilePage>('/api/v1/files', { query: params(), signal: controller.signal })
    if (seq !== requestSeq) return
    files.value = page.items
    nextCursor.value = page.nextCursor
    total.value = page.total ?? null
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

async function matching(id: string) {
  const page = await api<FilePage>('/api/v1/files', { query: { ...params(), id, limit: 1 } })
  return page.items[0] ?? null
}

async function reconcile(id: string) {
  const seq = requestSeq
  try {
    const fresh = await matching(id)
    if (seq !== requestSeq) return
    const index = files.value.findIndex(f => f.id === id)
    if (index < 0) return
    if (fresh) {
      files.value[index] = fresh
    }
    else {
      files.value.splice(index, 1)
      if (total.value) total.value--
    }
  }
  catch { /* the next full load corrects the list */ }
}

const selectedId = computed({
  get: () => typeof route.query.file === 'string' ? route.query.file : null,
  set: v => router.replace({ query: { ...route.query, file: v ?? undefined } }),
})

async function dropStaleSelection() {
  const id = selectedId.value
  if (!id || files.value.some(f => f.id === id)) return
  const seq = requestSeq
  const stillMatches = nextCursor.value ? await matching(id).catch(() => null) : null
  if (!stillMatches && seq === requestSeq && selectedId.value === id) selectedId.value = null
}

const filterKey = computed(() => JSON.stringify([q.value, type.value, tagIds.value, tagMatch.value, recursive.value]))
watch([folderId, filterKey, sort], async ([folder, filters], [previousFolder, previousFilters]) => {
  await load()
  if (folder === previousFolder && filters !== previousFilters) dropStaleSelection()
})
await Promise.all([refreshFolders().catch(() => {}), refreshTags().catch(() => {})])
await load()

const subfolders = computed(() => filtered.value ? [] : children(folderId.value))

function location(f: FileItem) {
  if (f.folderId === folderId.value) return null
  const full = path(f.folderId)
  const relative = full.slice(folderId.value ? path(folderId.value).length : 0)
  if (!relative.length) return null
  return { label: relative.map(x => x.name).join(' / '), full: [t('files.title'), ...full.map(x => x.name)].join(' / ') }
}
const locations = computed(() => new Map(files.value.map(f => [f.id, location(f)])))
const showLocation = computed(() => [...locations.value.values()].some(Boolean))

const countLine = computed(() => {
  if (filtered.value) {
    if (!total.value) return ''
    const matches = t('files.matching', { n: total.value }, total.value)
    return recursive.value ? `${matches} · ${t('files.includingSubfolders')}` : matches
  }
  return [
    subfolders.value.length ? t('folders.count', { n: subfolders.value.length }, subfolders.value.length) : null,
    total.value !== null ? t('files.count', { n: total.value }, total.value) : null,
  ].filter(Boolean).join(' · ')
})

const uploads = useUploads(() => { load(); refreshFolders().catch(() => {}) })
const processing = computed(() => filtered.value
  ? []
  : uploads.jobs.value.filter(j => (j.status === 'queued' || j.status === 'uploading') && uploads.folderOf(j.id) === folderId.value))
const picker = ref<HTMLInputElement>()

function onPick(event: Event) {
  const input = event.target as HTMLInputElement
  if (input.files) uploads.add(Array.from(input.files), folderId.value)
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
  if (e.dataTransfer?.files.length) uploads.add(Array.from(e.dataTransfer.files), folderId.value)
}

function onPaste(e: ClipboardEvent) {
  const target = e.target as HTMLElement | null
  if (target?.closest('input, textarea, [contenteditable="true"]')) return
  if (e.clipboardData?.files.length) uploads.add(Array.from(e.clipboardData.files), folderId.value)
}
onMounted(() => window.addEventListener('paste', onPaste))
onBeforeUnmount(() => window.removeEventListener('paste', onPaste))

const wide = ref(false)
let wideQuery: MediaQueryList | undefined
const onWide = () => { wide.value = !!wideQuery?.matches }
onMounted(() => {
  wideQuery = window.matchMedia('(min-width: 1280px)')
  onWide()
  wideQuery.addEventListener('change', onWide)
})
onBeforeUnmount(() => wideQuery?.removeEventListener('change', onWide))

const treeWide = ref(false)
let treeQuery: MediaQueryList | undefined
const onTreeWide = () => { treeWide.value = !!treeQuery?.matches }
onMounted(() => {
  treeQuery = window.matchMedia('(min-width: 1024px)')
  onTreeWide()
  treeQuery.addEventListener('change', onTreeWide)
})
onBeforeUnmount(() => treeQuery?.removeEventListener('change', onTreeWide))
const treeOpen = ref(false)

const explorerOpen = ref(true)
const explorerWidth = ref(240)
const explorerMin = 180
const explorerMax = 420
onMounted(() => {
  try {
    explorerOpen.value = localStorage.getItem('tessra.files.explorer') !== 'closed'
    const width = Number(localStorage.getItem('tessra.files.explorerWidth'))
    if (width) explorerWidth.value = Math.min(explorerMax, Math.max(explorerMin, width))
  }
  catch { /* storage unavailable */ }
})
watch(explorerOpen, v => remember('tessra.files.explorer', v ? 'open' : 'closed'))

function toggleExplorer() {
  if (treeWide.value) explorerOpen.value = !explorerOpen.value
  else treeOpen.value = true
}

function resizeExplorer(width: number) {
  explorerWidth.value = Math.round(Math.min(explorerMax, Math.max(explorerMin, width)))
  remember('tessra.files.explorerWidth', String(explorerWidth.value))
}

function startResize(e: PointerEvent) {
  const startX = e.clientX
  const start = explorerWidth.value
  const move = (ev: PointerEvent) => resizeExplorer(start + ev.clientX - startX)
  window.addEventListener('pointermove', move)
  window.addEventListener('pointerup', () => window.removeEventListener('pointermove', move), { once: true })
}

function onResizeKey(e: KeyboardEvent) {
  if (e.key === 'ArrowLeft') resizeExplorer(explorerWidth.value - 16)
  else if (e.key === 'ArrowRight') resizeExplorer(explorerWidth.value + 16)
  else return
  e.preventDefault()
}

const workspace = ref<HTMLElement>()
const gutter = ref(0)
let gutterObserver: ResizeObserver | undefined
onMounted(() => {
  gutterObserver = new ResizeObserver(() => {
    const el = workspace.value
    gutter.value = el ? el.offsetWidth - el.clientWidth : 0
  })
  watch(workspace, (el, old) => {
    if (old) gutterObserver?.unobserve(old)
    if (el) gutterObserver?.observe(el)
  }, { immediate: true })
})
onBeforeUnmount(() => gutterObserver?.disconnect())

const detailOpen = computed({
  get: () => !wide.value && !!selectedId.value,
  set: (v) => { if (!v) selectedId.value = null },
})

function onChanged(detail: FileDetail) {
  const item = files.value.find(f => f.id === detail.id)
  if (!item) return
  item.name = detail.name
  item.revision = detail.revision
  item.folderId = detail.folderId
  item.tags = detail.tags
  item.shareUrl = detail.shares.find(s => s.active)?.url ?? null
  reconcile(detail.id)
}

function onMoved(detail: FileDetail) {
  onChanged(detail)
  refreshFolders().catch(() => {})
}

function onDeleted(file: FileDetail, trashed: boolean) {
  if (files.value.some(f => f.id === file.id) && total.value) total.value--
  files.value = files.value.filter(f => f.id !== file.id)
  selectedId.value = null
  refreshFolders().catch(() => {})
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


function folderName(id: string | null) {
  return id ? byId.value.get(id)?.name ?? t('files.title') : t('files.title')
}

const nameDialog = ref<{ mode: 'create', parentId: string | null } | { mode: 'rename', folder: Folder } | null>(null)
const nameDialogOpen = computed({
  get: () => !!nameDialog.value,
  set: (v) => { if (!v) nameDialog.value = null },
})
const nameError = ref<string | null>(null)
const nameBusy = ref(false)
watch(nameDialog, () => { nameError.value = null })

async function submitName(name: string) {
  const dialog = nameDialog.value
  if (!dialog) return
  nameBusy.value = true
  nameError.value = null
  try {
    if (dialog.mode === 'create') {
      await createFolder(name, dialog.parentId)
      toast.add({ title: t('folders.created'), description: name.trim(), color: 'success', icon: 'i-lucide-check' })
    }
    else {
      await api(`/api/v1/folders/${dialog.folder.id}`, { method: 'PATCH', body: { name, revision: dialog.folder.revision } })
      toast.add({ title: t('folders.renamed'), description: name.trim(), color: 'success', icon: 'i-lucide-check' })
    }
    nameDialog.value = null
    await refreshFolders()
  }
  catch (e) {
    nameError.value = problemMessage(e)
  }
  finally {
    nameBusy.value = false
  }
}

type MoveTarget = { kind: 'folder', folder: Folder } | { kind: 'file', file: FileItem }
const moving = ref<MoveTarget | null>(null)
const moveOpen = computed({
  get: () => !!moving.value,
  set: (v) => { if (!v) moving.value = null },
})
const moveBusy = ref(false)

function openContainingFolder(f: FileItem) {
  router.push({ path: '/', query: { ...(f.folderId ? { folder: f.folderId } : {}), file: f.id } })
}
function fileMenu(f: FileItem): ContextMenuItem[][] {
  return [[
    ...(f.folderId !== folderId.value ? [{ label: t('files.openFolder'), icon: 'i-lucide-folder-open', onSelect: () => openContainingFolder(f) }] : []),
    { label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => { moving.value = { kind: 'file', file: f } } },
  ]]
}

async function moveFile(file: Pick<FileItem, 'id' | 'name' | 'revision'>, destination: string | null) {
  const detail = await api<FileDetail>(`/api/v1/files/${file.id}/move`, { method: 'POST', body: { folderId: destination, revision: file.revision } })
  onMoved(detail)
}

async function moveTo(destination: string | null) {
  const target = moving.value
  if (!target) return
  moveBusy.value = true
  try {
    if (target.kind === 'folder') {
      await api(`/api/v1/folders/${target.folder.id}/move`, { method: 'POST', body: { folderId: destination, revision: target.folder.revision } })
      await refreshFolders()
    }
    else {
      await moveFile(target.file, destination)
    }
    toast.add({ title: t('move.moved', { name: folderName(destination) }), description: target.kind === 'folder' ? target.folder.name : target.file.name, color: 'success', icon: 'i-lucide-check' })
    moving.value = null
  }
  catch (e) {
    toast.add({ title: t('move.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    await Promise.all([load(), refreshFolders()])
  }
  finally {
    moveBusy.value = false
  }
}

const { data: info } = useAsyncData('instance', () => api<InstanceInfo>('/api/v1/instance'))
const trashingFolder = ref<Folder | null>(null)
const trashFolderOpen = computed({
  get: () => !!trashingFolder.value,
  set: (v) => { if (!v) trashingFolder.value = null },
})

async function trashFolder() {
  const folder = trashingFolder.value
  if (!folder) return
  const trashed = (info.value?.trashRetentionDays ?? 0) > 0
  try {
    const inside = !!folderId.value && subtree(folder.id).has(folderId.value)
    await api(`/api/v1/folders/${folder.id}`, { method: 'DELETE' })
    trashingFolder.value = null
    await refreshFolders()
    if (inside) await router.push({ path: '/', query: folder.parentId ? { folder: folder.parentId } : {} })
    else await load()
    toast.add({
      title: t(trashed ? 'folders.trashed' : 'folders.deleted'),
      description: folder.name,
      color: 'success',
      icon: 'i-lucide-check',
      actions: trashed ? [{ label: t('files.undo'), color: 'neutral', variant: 'outline', onClick: () => { restoreFolder(folder.id) } }] : undefined,
    })
  }
  catch (e) {
    toast.add({ title: t('folders.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

async function restoreFolder(id: string) {
  try {
    await api(`/api/v1/trash/${id}/restore`, { method: 'POST' })
    await Promise.all([load(), refreshFolders()])
  }
  catch (e) {
    toast.add({ title: t('files.restoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

function folderMenu(folder: Folder) {
  return [[
    { label: t('folders.newSubfolder'), icon: 'i-lucide-folder-plus', onSelect: () => { nameDialog.value = { mode: 'create', parentId: folder.id } } },
    { label: t('folders.rename'), icon: 'i-lucide-pencil', onSelect: () => { nameDialog.value = { mode: 'rename', folder } } },
    { label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => { moving.value = { kind: 'folder', folder } } },
  ], [
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { trashingFolder.value = folder } },
  ]]
}

const drag = useDragMove()
const dropTarget = ref<string | null>(null)
watch(drag.movedFile, (detail) => { if (detail) onMoved(detail) })
watch(drag.failed, () => { load() })

function onFolderDragOver(e: DragEvent, id: string | null) {
  if (drag.over(e, id)) dropTarget.value = id ?? 'root'
}

function onFolderDrop(e: DragEvent, id: string | null) {
  dropTarget.value = null
  drag.drop(e, id)
}

</script>

<template>
  <UDashboardPanel
    id="files"
    :ui="{ body: 'p-0 sm:p-0 gap-0 sm:gap-0 flex-row overflow-hidden' }"
    @dragenter.prevent="onDragEnter"
    @dragover.prevent
    @dragleave="onDragLeave"
    @drop.prevent="onDrop"
  >
    <template #header>
      <UDashboardNavbar :title="t('files.title')" :ui="{ title: 'truncate' }">
        <template #leading>
          <UDashboardSidebarCollapse />
          <UTooltip v-if="!(treeWide && explorerOpen)" :text="t('folders.showTree')">
            <UButton icon="i-lucide-list-tree" color="neutral" variant="ghost" :aria-label="t('folders.showTree')" @click="toggleExplorer" />
          </UTooltip>
        </template>
        <template #right>
          <UButton
            icon="i-lucide-folder-plus" color="neutral" variant="outline"
            :aria-label="t('folders.new')" @click="nameDialog = { mode: 'create', parentId: folderId }"
          >
            <span class="hidden sm:inline">{{ t('folders.new') }}</span>
          </UButton>
          <input ref="picker" type="file" multiple class="hidden" data-testid="file-input" @change="onPick">
          <UButton icon="i-lucide-upload" @click="picker?.click()">
            {{ t('files.upload') }}
          </UButton>
        </template>
      </UDashboardNavbar>

    </template>

    <template #body>
      <aside
        v-if="treeWide && explorerOpen"
        class="shrink-0 bg-default border-e border-default"
        :style="{ width: `${explorerWidth}px` }"
        :aria-label="t('nav.folders')"
      >
        <FilesFolderTree :menu="folderMenu" hideable @hide="explorerOpen = false" @create="nameDialog = { mode: 'create', parentId: $event }" />
      </aside>
      <div
        v-if="treeWide && explorerOpen"
        role="separator"
        aria-orientation="vertical"
        tabindex="0"
        :aria-label="t('folders.resize')"
        :aria-valuenow="explorerWidth"
        :aria-valuemin="explorerMin"
        :aria-valuemax="explorerMax"
        class="w-1 -ms-1 shrink-0 cursor-col-resize z-10 hover:bg-primary/40 focus-visible:bg-primary/60 focus-visible:outline-none transition-colors"
        @pointerdown.prevent="startResize"
        @dblclick="resizeExplorer(240)"
        @keydown="onResizeKey"
      />

      <div ref="workspace" class="flex-1 min-w-0 overflow-y-auto p-4 sm:p-6 [--workspace-pad:1rem] sm:[--workspace-pad:1.5rem] flex flex-col gap-4" :class="{ 'pb-40 sm:pb-40': uploads.jobs.value.length }" :style="gutter ? { paddingInlineEnd: `max(0px, calc(var(--workspace-pad) - ${gutter}px))` } : undefined">
      <nav v-if="folderId" :aria-label="t('folders.breadcrumb')" class="-mb-1">
        <ol class="flex flex-wrap items-center gap-1 text-sm min-w-0" data-testid="breadcrumb">
          <li v-for="(item, i) in breadcrumb" :key="i" class="flex items-center gap-1 min-w-0">
            <UIcon v-if="i > 0" name="i-lucide-chevron-right" class="size-4 shrink-0 text-dimmed" />
            <span v-if="i === breadcrumb.length - 1" class="truncate text-highlighted font-medium" aria-current="page">{{ item.label }}</span>
            <NuxtLink
              v-else
              :to="item.to"
              class="truncate rounded-sm px-1 text-muted hover:text-highlighted"
              :class="{ 'ring-2 ring-primary': dropTarget === (i === 0 ? 'root' : path(folderId)[i - 1]?.id) }"
              @dragover="onFolderDragOver($event, i === 0 ? null : path(folderId)[i - 1]!.id)"
              @dragleave="dropTarget = null"
              @drop.prevent.stop="onFolderDrop($event, i === 0 ? null : path(folderId)[i - 1]!.id)"
            >
              {{ item.label }}
            </NuxtLink>
          </li>
        </ol>
      </nav>

      <div class="flex flex-col gap-4">
        <div class="min-w-0">
          <h2 class="text-2xl font-semibold text-highlighted truncate" data-testid="folder-heading">
            {{ currentFolder?.name ?? t('folders.allFiles') }}
          </h2>
          <p class="text-meta text-muted tabular-nums mt-0.5" data-testid="result-count">
            {{ countLine }}
          </p>
        </div>
        <div class="flex flex-wrap items-center gap-2">
          <UInput
            v-model="search" icon="i-lucide-search" :placeholder="t(folderId ? 'files.searchFolder' : 'files.searchAll')" :aria-label="t('files.searchLabel')"
            class="w-full sm:w-auto sm:flex-1 sm:min-w-44 sm:max-w-72" :ui="{ base: 'ring-default' }" data-testid="file-search"
          />
          <USelect v-model="typeFilter" :items="typeOptions" :aria-label="t('files.typeLabel')" class="w-36" :ui="{ base: 'ring-default' }" data-testid="type-filter" />
          <USelectMenu
            v-if="allTags.length || tagIds.length" v-model="tagFilter" multiple :items="tagItems" value-key="value" icon="i-lucide-tag"
            :placeholder="t('files.allTags')" :aria-label="t('files.tagLabel', { tag: tagSummary })" :search-input="{ placeholder: t('files.searchTags') }"
            class="w-44" :ui="{ base: 'ring-default' }" data-testid="tag-filter"
          >
            <template #default>
              <span class="truncate" :class="{ 'text-dimmed': !tagIds.length }">{{ tagSummary }}</span>
            </template>
          </USelectMenu>
          <USelect v-model="sort" :items="sortOptions" :aria-label="t('files.sortLabel')" class="w-44 sm:ms-auto" :ui="{ base: 'ring-default' }" />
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
        <div v-if="filtered" class="flex flex-wrap items-center gap-2 -mt-1" data-testid="filter-bar">
          <UButton
            v-for="tag in selectedTags" :key="tag.id" size="xs" color="neutral" variant="outline" trailing-icon="i-lucide-x"
            :aria-label="t('files.removeTag', { name: tag.name })" class="max-w-48" @click="removeTag(tag.id)"
          >
            <span class="truncate">{{ tag.name }}</span>
          </UButton>
          <USelect
            v-if="tagIds.length > 1" v-model="tagMatchFilter" :items="matchOptions" size="xs" :aria-label="t('files.tagMatchLabel')"
            class="w-28" :ui="{ base: 'ring-default' }" data-testid="tag-match"
          />
          <UCheckbox v-if="folderId" v-model="includeSubfoldersFilter" size="sm" :label="t('files.includeSubfolders')" class="px-1" data-testid="include-subfolders" />
          <UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" @click="clearFilters">
            {{ t('files.clearFilters') }}
          </UButton>
        </div>
      </div>

      <h3 v-if="subfolders.length && !error" class="text-sm font-medium text-muted -mb-2">
        {{ t('nav.folders') }}
      </h3>
      <ul v-if="subfolders.length && !error" class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,220px)]" data-testid="folder-list" :aria-label="t('folders.listLabel')">
        <li
          v-for="folder in subfolders"
          :key="folder.id"
          class="group flex items-center min-w-0 rounded-lg border bg-muted transition-colors"
          :class="dropTarget === folder.id ? 'border-primary ring-1 ring-primary' : 'border-default hover:border-accented hover:bg-elevated/60'"
          draggable="true"
          @dragstart="drag.startFolder($event, folder.id)"
          @dragend="drag.end()"
          @dragover="onFolderDragOver($event, folder.id)"
          @dragleave="dropTarget = null"
          @drop.prevent.stop="onFolderDrop($event, folder.id)"
        >
          <NuxtLink :to="{ path: '/', query: { folder: folder.id } }" class="flex items-center gap-2 min-w-0 flex-1 px-3 py-2.5 rounded-s-lg focus-visible:outline-2 focus-visible:outline-primary">
            <UIcon name="i-lucide-folder" class="size-5 shrink-0 text-muted" />
            <span class="min-w-0">
              <span class="block truncate" :title="folder.name">{{ folder.name }}</span>
              <span class="block text-meta text-muted tabular-nums">{{ t('files.count', { n: folder.fileCount }, folder.fileCount) }}</span>
            </span>
          </NuxtLink>
          <UDropdownMenu :items="folderMenu(folder)" :content="{ align: 'end' }">
            <UButton
              icon="i-lucide-ellipsis" color="neutral" variant="ghost" size="sm"
              class="me-1 shrink-0 pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-within:opacity-100 pointer-fine:data-[state=open]:opacity-100"
              :aria-label="t('folders.actionsFor', { name: folder.name })"
            />
          </UDropdownMenu>
        </li>
      </ul>

      <h3 v-if="subfolders.length && (files.length || processing.length) && !error" class="text-sm font-medium text-muted -mb-2">
        {{ t('files.title') }}
      </h3>
      <UAlert v-if="error" color="error" variant="subtle" :title="t('files.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
          <UButton v-if="folderId" size="xs" color="neutral" variant="outline" to="/">
            {{ t('folders.backToFiles') }}
          </UButton>
        </template>
      </UAlert>

      <template v-else-if="files.length === 0 && !loading && subfolders.length === 0 && processing.length === 0">
        <UEmpty
          v-if="filtered"
          icon="i-lucide-search-x"
          :title="t('files.noMatches')"
          :actions="[
            { label: t('files.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters },
            ...(folderId && !includeSubfolders ? [{ label: t('files.searchSubfolders'), color: 'neutral' as const, variant: 'ghost' as const, onClick: () => setFilters({ recursive: undefined }) }] : []),
          ]"
          class="py-16"
          data-testid="no-matches"
        />
        <UEmpty
          v-else-if="folderId"
          icon="i-lucide-folder-open"
          :title="t('folders.emptyTitle')"
          :description="t('folders.emptyDescription')"
          :actions="[
            { label: t('files.chooseFiles'), icon: 'i-lucide-upload', onClick: () => picker?.click() },
            { label: t('folders.new'), icon: 'i-lucide-folder-plus', color: 'neutral', variant: 'outline', onClick: () => { nameDialog = { mode: 'create', parentId: folderId } } },
          ]"
          class="py-16"
          data-testid="folder-empty"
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

      <ul v-else-if="view === 'grid' && (files.length || processing.length)" class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,220px)]" data-testid="file-list">
        <li v-for="job in processing" :key="`job-${job.id}`" :aria-label="t('files.uploading', { name: job.name })" aria-busy="true" data-testid="file-processing">
          <div class="rounded-lg border border-dashed border-accented overflow-hidden bg-default">
            <div class="relative aspect-[4/3] overflow-hidden bg-elevated/60 grid place-items-center">
              <UIcon name="i-lucide-loader-circle" class="size-8 text-dimmed animate-spin motion-reduce:animate-none" />
              <UProgress :model-value="Math.round(job.progress * 100)" size="2xs" class="absolute inset-x-0 bottom-0" :ui="{ base: 'rounded-none' }" />
            </div>
            <div class="h-14 px-3 flex flex-col justify-center border-t border-default">
              <p class="truncate text-muted" :title="job.name">
                {{ job.name }}
              </p>
              <p class="text-meta text-dimmed tabular-nums">
                {{ formatBytes(job.size) }} · {{ t('uploads.status.uploading') }}
              </p>
            </div>
          </div>
        </li>
        <li v-for="f in files" :key="f.id">
          <UContextMenu :items="fileMenu(f)">
            <button
              type="button" class="group relative w-full text-start rounded-lg border overflow-hidden bg-default transition-[border-color,box-shadow] focus-visible:outline-3"
              :class="selectedId === f.id ? 'border-primary' : 'border-default hover:border-accented hover:shadow-md'"
              :aria-current="selectedId === f.id || undefined"
              draggable="true"
              @dragstart="drag.startFile($event, f)"
              @click="selectedId = f.id"
            >
              <div class="relative aspect-[4/3] overflow-hidden grid place-items-center bg-elevated">
                <img v-if="isImage(f)" :src="f.contentUrl" alt="" loading="lazy" class="absolute inset-0 size-full object-contain">
                <UIcon v-else :name="fileIcon(f.mimeType)" class="size-10 text-dimmed" />
                <span
                  aria-hidden="true"
                  class="absolute top-2 start-2 grid place-items-center size-4 rounded-sm border shadow-xs"
                  :class="selectedId === f.id ? 'bg-primary border-primary text-inverted' : 'bg-default border-accented opacity-0 group-hover:opacity-100'"
                >
                  <UIcon v-if="selectedId === f.id" name="i-lucide-check" class="size-3" />
                </span>
              </div>
              <div class="h-14 px-3 flex items-center gap-2 border-t border-default">
                <div class="min-w-0 flex-1">
                  <p class="truncate text-default" :class="{ 'text-highlighted font-medium': selectedId === f.id }" :title="f.name">
                    {{ f.name }}
                  </p>
                  <p v-if="locations.get(f.id)" class="text-meta text-muted tabular-nums truncate" :title="locations.get(f.id)!.full" data-testid="file-location">
                    {{ locations.get(f.id)!.label }} · {{ formatBytes(f.size) }}
                  </p>
                  <p v-else class="text-meta text-muted tabular-nums truncate">
                    {{ formatBytes(f.size) }} · {{ formatDay(f.createdAt) }}
                  </p>
                </div>
                <UIcon
                  :name="accessStatus[f.shareUrl ? 'shared' : 'private'].icon" class="size-4 shrink-0 text-muted"
                  :aria-label="t(f.shareUrl ? 'files.shared' : 'files.private')" role="img"
                />
              </div>
            </button>
          </UContextMenu>
        </li>
      </ul>

      <div v-else-if="files.length" class="shrink-0 border border-default rounded-md overflow-x-auto">
        <table class="w-full" data-testid="file-list">
          <thead class="text-muted text-meta text-start bg-muted">
            <tr class="border-b border-default">
              <th class="text-start font-medium px-3 py-2">
                {{ t('files.column.name') }}
              </th>
              <th v-if="showLocation" class="text-start font-medium px-3 py-2 hidden sm:table-cell">
                {{ t('files.column.location') }}
              </th>
              <th v-else class="text-start font-medium px-3 py-2 hidden sm:table-cell">
                {{ t('files.column.type') }}
              </th>
              <th class="text-end font-medium px-3 py-2">
                {{ t('files.column.size') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden xl:table-cell">
                {{ t('files.column.tags') }}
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
            <UContextMenu v-for="f in files" :key="f.id" :items="fileMenu(f)">
              <tr class="h-12 cursor-pointer" :class="selectedId === f.id ? 'bg-elevated' : 'hover:bg-elevated/50'" :aria-current="selectedId === f.id || undefined" @click="selectedId = f.id">
                <td class="px-3 py-2 max-w-0 min-w-40 w-1/2">
                  <button type="button" class="flex items-center gap-2 min-w-0 w-full text-start" @click.stop="selectedId = f.id">
                    <UIcon :name="fileIcon(f.mimeType)" class="size-4 shrink-0 text-muted" />
                    <span class="truncate" :title="f.name">{{ f.name }}</span>
                  </button>
                </td>
                <td v-if="showLocation" class="px-3 py-2 text-muted hidden sm:table-cell truncate max-w-48" :title="locations.get(f.id)?.full">
                  {{ locations.get(f.id)?.label }}
                </td>
                <td v-else class="px-3 py-2 text-muted hidden sm:table-cell truncate max-w-48">
                  {{ f.mimeType }}
                </td>
                <td class="px-3 py-2 text-end tabular-nums whitespace-nowrap">
                  {{ formatBytes(f.size) }}
                </td>
                <td class="px-3 py-2 hidden xl:table-cell max-w-56">
                  <div class="flex flex-wrap gap-1">
                    <NuxtLink
                      v-for="tag in f.tags.slice(0, 3)" :key="tag.id" :to="{ path: '/', query: { ...(folderId ? { folder: folderId } : {}), tag: tag.id } }"
                      class="max-w-full rounded-md focus-visible:outline-2 focus-visible:outline-primary" @click.stop
                    >
                      <UBadge size="sm" color="neutral" variant="outline" class="max-w-full hover:bg-elevated">
                        <span class="truncate">{{ tag.name }}</span>
                      </UBadge>
                    </NuxtLink>
                    <span v-if="f.tags.length > 3" class="text-meta text-muted">+{{ f.tags.length - 3 }}</span>
                  </div>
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
            </UContextMenu>
          </tbody>
        </table>
      </div>

      <div v-if="nextCursor && !error" class="flex justify-center">
        <UButton color="neutral" variant="outline" :loading="loadingMore" @click="loadMore">
          {{ t('files.loadMore') }}
        </UButton>
      </div>
      </div>

      <div
        v-if="dragging"
        class="fixed inset-0 z-50 grid place-items-center bg-default/80 border-2 border-dashed border-primary pointer-events-none"
      >
        <p class="text-section text-highlighted">
          {{ t('files.dropToUpload') }}
        </p>
      </div>

      <USlideover v-if="!treeWide" v-model:open="treeOpen" side="left" :title="t('nav.folders')" :ui="{ content: 'max-w-xs', body: 'p-2 sm:p-2' }">
        <template #body>
          <FilesFolderTree :menu="folderMenu" @navigate="treeOpen = false" @create="treeOpen = false; nameDialog = { mode: 'create', parentId: $event }" />
        </template>
      </USlideover>

      <USlideover v-model:open="detailOpen" :title="t('files.detailsTitle')" :ui="{ content: 'max-w-lg overflow-y-auto' }">
        <template #content>
          <FileDetail v-if="selectedId" :id="selectedId" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="selectedId = null" />
        </template>
      </USlideover>

      <FilesUploadQueue :uploads="uploads" @open="selectedId = $event" />

      <FilesFolderNameDialog
        v-model:open="nameDialogOpen"
        :title="t(nameDialog?.mode === 'rename' ? 'folders.renameTitle' : 'folders.newTitle')"
        :submit-label="t(nameDialog?.mode === 'rename' ? 'folders.rename' : 'folders.create')"
        :initial="nameDialog?.mode === 'rename' ? nameDialog.folder.name : ''"
        :error="nameError"
        :busy="nameBusy"
        @submit="submitName"
      />

      <FilesMoveDialog
        v-model:open="moveOpen"
        :title="t('move.title')"
        :description="moving?.kind === 'folder' ? moving.folder.name : moving?.file.name"
        :current-id="moving?.kind === 'folder' ? moving.folder.parentId : moving?.file.folderId ?? null"
        :blocked="moving?.kind === 'folder' ? subtree(moving.folder.id) : undefined"
        :busy="moveBusy"
        @select="moveTo"
      />

      <UModal v-model:open="trashFolderOpen" :title="t((info?.trashRetentionDays ?? 0) > 0 ? 'folders.trashTitle' : 'folders.deleteTitle')">
        <template #body>
          <div class="text-sm space-y-2">
            <i18n-t :keypath="(info?.trashRetentionDays ?? 0) > 0 ? 'folders.trashBody' : 'folders.deleteBody'" tag="p" :plural="info?.trashRetentionDays ?? 0">
              <template #name>
                <strong class="break-all">{{ trashingFolder?.name }}</strong>
              </template>
              <template #days>
                {{ info?.trashRetentionDays }}
              </template>
            </i18n-t>
            <p>{{ t('folders.linksOff') }}</p>
          </div>
        </template>
        <template #footer>
          <div class="flex w-full justify-end gap-2">
            <UButton color="neutral" variant="ghost" @click="trashingFolder = null">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" @click="trashFolder">
              {{ (info?.trashRetentionDays ?? 0) > 0 ? t('fileDetail.moveToTrash') : t('common.delete') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>

  <UDashboardPanel
    v-if="wide && selectedId"
    id="file-inspector"
    :default-size="22.5"
    :min-size="20"
    :max-size="36"
    resizable
    :ui="{ body: 'p-0 sm:p-0 gap-0 sm:gap-0' }"
  >
    <template #body>
      <FileDetail :id="selectedId" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="selectedId = null" />
    </template>
  </UDashboardPanel>
</template>
