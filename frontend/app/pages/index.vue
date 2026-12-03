<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'

const route = useRoute()
const router = useRouter()
const toast = useToast()
const { t, te } = useI18n()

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

const remembered = sortValues.find(v => v === stored('avenvail.files.sort')) ?? 'newest'
const view = ref<'grid' | 'list'>(stored('avenvail.files.view') === 'list' ? 'list' : 'grid')
watch(view, v => remember('avenvail.files.view', v))

const { refresh: refreshFolders, create: createFolder, children, path, subtree, byId } = useFolders()
const { tags: allTags, loaded: tagsLoaded, byId: tagsById, refresh: refreshTags } = useTags()
const { loaded: fieldsLoaded, refresh: refreshFields } = useFields()

const folderId = computed(() => typeof route.query.folder === 'string' ? route.query.folder : null)
const currentFolder = computed(() => folderId.value ? byId.value.get(folderId.value) ?? null : null)
const breadcrumb = computed(() => [
  { label: t('files.title'), icon: 'i-lucide-files', to: { path: '/' } },
  ...path(folderId.value).map(f => ({ label: f.name, to: { path: '/', query: { folder: f.id } } })),
])

const q = computed(() => typeof route.query.q === 'string' ? route.query.q.trim() : '')
const includeSubfolders = computed(() => route.query.recursive !== 'false')
const filtered = computed(() => !!q.value)
const recursive = computed(() => !!folderId.value && filtered.value && includeSubfolders.value)
const words = computed(() => hasSearchWords(q.value))

const sort = ref(words.value ? 'best' : remembered)
let sortBeforeSearch = remembered
watch(sort, (v) => {
  if (v !== 'best') remember('avenvail.files.sort', v)
})
watch(words, (now) => {
  if (now && sort.value !== 'best') {
    sortBeforeSearch = sort.value
    sort.value = 'best'
  }
  else if (!now && sort.value === 'best') {
    sort.value = sortBeforeSearch
  }
})
const sortOptions = computed(() => [...(words.value ? ['best'] : []), ...sortValues].map(value => ({ label: t(`files.sort.${value}`), value })))

type QueryPatch = Record<string, string | string[] | undefined>
function setFilters(patch: QueryPatch, replace = false) {
  const query: QueryPatch = { ...route.query as QueryPatch, ...patch }
  for (const key of Object.keys(query)) {
    const value = query[key]
    if (value === undefined || value === '' || (Array.isArray(value) && !value.length)) delete query[key]
  }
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

/** Old links filtered with type=, tag= and match=; they now become search filters. */
watch([() => route.query, tagsLoaded], () => {
  const raw = route.query.tag
  const tagList = (Array.isArray(raw) ? raw : [raw]).filter((v): v is string => typeof v === 'string' && v.length > 0)
  const legacyType = typeValues.find(v => v === route.query.type)
  if (!tagList.length && !route.query.type && !route.query.match) return
  if (tagList.length && !tagsLoaded.value) return
  const names = tagList.map(id => tagsById.value.get(id)?.name).filter((n): n is string => !!n)
  const filters: SearchFilter[] = [
    ...(legacyType ? [{ key: 'type', op: ':' as const, negated: false, values: [legacyType] }] : []),
    ...(route.query.match === 'any' && names.length > 1
      ? [{ key: 'tag', op: ':' as const, negated: false, values: names }]
      : names.map(name => ({ key: 'tag', op: ':' as const, negated: false, values: [name] }))),
  ]
  const next = [q.value, ...filters.map(formatSearchFilter)].filter(Boolean).join(' ')
  setFilters({ q: next || undefined, tag: undefined, type: undefined, match: undefined }, true)
}, { immediate: true })

const includeSubfoldersFilter = computed({
  get: () => includeSubfolders.value,
  set: (v: boolean | 'indeterminate') => setFilters({ recursive: v === false ? 'false' : undefined }),
})

const parsed = ref<SearchQueryResult & { q: string }>({ q: '', parts: [], problems: [] })
let parseSeq = 0
async function parse(text: string) {
  const seq = ++parseSeq
  const result = text
    ? await api<SearchQueryResult>('/api/v1/files/search-query', { query: { q: text } }).catch(() => ({ parts: [], problems: [] }))
    : { parts: [], problems: [] }
  if (seq === parseSeq) parsed.value = { q: text, ...result }
}
watch(q, v => parse(v), { immediate: true })
const filterParts = computed(() => parsed.value.parts.filter(p => p.kind === 'filter'))

function problemText(problem: SearchProblem) {
  return te(`searchErrors.${problem.code}`) ? t(`searchErrors.${problem.code}`, problem.args) : problem.message
}

function chipLabel(part: SearchPart) {
  if (part.problem) return parsed.value.q.slice(part.start, part.start + part.length)
  const name = part.property === 'field' ? part.label ?? part.key : t(`search.property.${part.property}`)
  const values = part.property === 'type' ? part.values.map(v => t(`files.type.${v.toLowerCase()}`)) : part.values
  if (!values.length) return t(part.negated ? 'search.chip.none' : 'search.chip.any', { name })
  if (part.op !== ':') return `${name} ${part.op} ${values[0]}`
  return t(part.negated ? 'search.chip.not' : 'search.chip.is', { name, values: values.join(', ') })
}

function removePart(part: SearchPart) {
  clearTimeout(searchTimer)
  search.value = removeSearchParts(parsed.value.q, [part])
  setFilters({ q: search.value || undefined })
}

const builder = ref<{ reset: () => void }>()
const builderOpen = ref(false)
watch(builderOpen, async (open) => {
  if (!open) return
  await Promise.all([
    fieldsLoaded.value ? null : refreshFields().catch(() => {}),
    tagsLoaded.value ? null : refreshTags().catch(() => {}),
    parsed.value.q === search.value.trim() ? null : parse(search.value.trim()),
  ])
  await nextTick()
  builder.value?.reset()
})

const invalidSearch = computed(() => {
  const data = (error.value as { data?: Problem } | null)?.data
  if (data?.code !== 'search_invalid') return []
  return ((data.args?.problems ?? []) as SearchProblem[]).map(problemText)
})

function clearFilters() {
  clearTimeout(searchTimer)
  search.value = ''
  setFilters({ q: undefined, recursive: undefined })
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
    folder: folderId.value ?? undefined,
    recursive: recursive.value ? 'true' : undefined,
    cursor,
  }
}

async function load() {
  const seq = ++requestSeq
  liveList.reset()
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

let pendingQuery: QueryPatch | null = null
let writingQuery = false
async function patchQuery(patch: QueryPatch) {
  pendingQuery = { ...pendingQuery, ...patch }
  if (writingQuery) return
  writingQuery = true
  try {
    while (pendingQuery) {
      const next = pendingQuery
      pendingQuery = null
      await router.replace({ query: { ...route.query, ...next } })
    }
  }
  finally {
    writingQuery = false
  }
}

const selection = useFileSelection(() => files.value.map(f => f.id))
const automation = useFileAutomation(() => files.value, reconcile)
const liveList = useLiveFileList({
  files,
  total,
  sort,
  hasMore: () => !!nextCursor.value,
  params: () => params(),
  generation: () => requestSeq,
  reload: load,
  atTop: () => (workspace.value?.scrollTop ?? 0) < 80,
})
useFallbackPoll(() => refreshFolders().catch(() => {}), 60_000)

async function showNewFiles() {
  await liveList.showIncoming()
  workspace.value?.scrollTo({ top: 0, behavior: 'smooth' })
}
const extras = ref(new Map<string, FileItem>())
const checkMode = ref(false)
const inspectorOpen = ref(true)
const routeFile = computed(() => typeof route.query.file === 'string' ? route.query.file : null)
const selectedId = computed({
  get: () => selection.size.value === 1 ? [...selection.ids.value][0]! : null,
  set: (v) => { if (v) selection.only(v); else selection.clear() },
})
const multi = computed(() => selection.size.value > 1)
const selectedFiles = computed(() => {
  const loaded = new Map(files.value.map(f => [f.id, f]))
  return [...selection.ids.value].map(id => loaded.get(id) ?? extras.value.get(id)).filter((f): f is FileItem => !!f)
})

watch(routeFile, (id) => {
  if (writingQuery) return
  checkMode.value = false
  inspectorOpen.value = true
  if (id && !(selection.size.value === 1 && selection.has(id))) selection.only(id)
  else if (!id && selection.size.value === 1) selection.clear()
}, { immediate: true })
watch(selection.size, (n) => { if (!n) inspectorOpen.value = true })
watch(selectedId, (id) => { if (id !== routeFile.value) patchQuery({ file: id ?? undefined }) })

async function pruneSelection() {
  const seq = requestSeq
  const loaded = new Set(files.value.map(f => f.id))
  const missing = [...selection.ids.value].filter(id => !loaded.has(id))
  const kept: FileItem[] = []
  if (missing.length && nextCursor.value) {
    try {
      for (let i = 0; i < missing.length; i += 200) {
        const page = await api<FilePage>('/api/v1/files', { query: { ...params(), id: missing.slice(i, i + 200), limit: 200 } })
        kept.push(...page.items)
      }
    }
    catch {
      return
    }
  }
  if (seq !== requestSeq) return
  extras.value = new Map(kept.map(f => [f.id, f]))
  const keep = new Set(kept.map(f => f.id))
  selection.replace([...selection.ids.value].filter(id => loaded.has(id) || keep.has(id)))
}

const filterKey = computed(() => JSON.stringify([q.value, recursive.value]))
watch([folderId, filterKey, sort], async ([folder, filters], [previousFolder, previousFilters]) => {
  if (folder !== previousFolder) {
    extras.value = new Map()
    selection.replace(routeFile.value ? [routeFile.value] : [], routeFile.value)
  }
  await load()
  if (folder === previousFolder && filters !== previousFilters) pruneSelection()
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
    explorerOpen.value = localStorage.getItem('avenvail.files.explorer') !== 'closed'
    const width = Number(localStorage.getItem('avenvail.files.explorerWidth'))
    if (width) explorerWidth.value = Math.min(explorerMax, Math.max(explorerMin, width))
  }
  catch { /* storage unavailable */ }
})
watch(explorerOpen, v => remember('avenvail.files.explorer', v ? 'open' : 'closed'))

function toggleExplorer() {
  if (treeWide.value) explorerOpen.value = !explorerOpen.value
  else treeOpen.value = true
}

function resizeExplorer(width: number) {
  explorerWidth.value = Math.round(Math.min(explorerMax, Math.max(explorerMin, width)))
  remember('avenvail.files.explorerWidth', String(explorerWidth.value))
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
  get: () => !wide.value && !!selectedId.value && !checkMode.value && inspectorOpen.value,
  set: (v) => { inspectorOpen.value = v },
})

function onChanged(detail: FileDetail) {
  const item = files.value.find(f => f.id === detail.id)
  if (!item) return
  item.name = detail.name
  item.revision = detail.revision
  item.folderId = detail.folderId
  item.tags = detail.tags
  item.shareUrl = detail.shares.find(s => s.active)?.url ?? null
  item.thumbnailUrl = detail.thumbnailUrl
  item.width = detail.width
  item.height = detail.height
  item.takenAt = detail.takenAt
  reconcile(detail.id)
}

function onMoved(detail: FileDetail) {
  onChanged(detail)
  refreshFolders().catch(() => {})
}

function onDeleted(file: FileDetail, trashed: boolean) {
  if (files.value.some(f => f.id === file.id) && total.value) total.value--
  files.value = files.value.filter(f => f.id !== file.id)
  selection.clear()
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

const previewId = computed(() => typeof route.query.preview === 'string' ? route.query.preview : null)
const previewItems = computed(() => {
  const id = previewId.value
  return id && multi.value && selection.has(id) ? files.value.filter(f => selection.has(f.id)) : files.value
})
function openPreview(id: string) {
  patchQuery({ preview: id })
}
function closePreview() {
  const id = previewId.value
  if (id && !multi.value) selection.only(id)
  patchQuery({ preview: undefined })
}
function previewDetails(id: string) {
  selection.only(id)
  inspectorOpen.value = true
  patchQuery({ preview: undefined })
}

let spaceDown = false
let lastClick: { id: string, at: number } | null = null
function onItemClick(e: MouseEvent, f: FileItem) {
  if (spaceDown || e.detail > 1) return
  checkMode.value = false
  if (!e.shiftKey && !e.ctrlKey && !e.metaKey) inspectorOpen.value = true
  lastClick = { id: f.id, at: e.timeStamp }
  selection.click(e, f.id)
}
function onDoubleClick(e: MouseEvent) {
  if (lastClick && e.timeStamp - lastClick.at < 800 && !e.shiftKey && !e.ctrlKey && !e.metaKey) openPreview(lastClick.id)
  lastClick = null
}

const checkShift = ref(false)
function onCheck(id: string) {
  checkMode.value = true
  if (checkShift.value) selection.range(id, true)
  else selection.toggle(id)
  checkShift.value = false
}

function neighbour(from: HTMLElement, key: string) {
  const items = [...(workspace.value?.querySelectorAll<HTMLElement>('[data-file-id]') ?? [])]
  const i = items.indexOf(from)
  if (i < 0) return null
  if (view.value === 'list' || key === 'ArrowLeft' || key === 'ArrowRight') {
    return items[i + (key === 'ArrowLeft' || key === 'ArrowUp' ? -1 : 1)] ?? null
  }
  const box = from.getBoundingClientRect()
  const down = key === 'ArrowDown'
  const rows = items.filter((el) => {
    const top = el.getBoundingClientRect().top
    return down ? top > box.top + 4 : top < box.top - 4
  })
  if (!rows.length) return null
  const rowTop = rows.map(el => el.getBoundingClientRect().top).reduce((a, b) => down ? Math.min(a, b) : Math.max(a, b))
  const centre = box.left + box.width / 2
  return rows
    .filter(el => Math.abs(el.getBoundingClientRect().top - rowTop) < 4)
    .reduce((best, el) => {
      const d = (r: DOMRect) => Math.abs(r.left + r.width / 2 - centre)
      return d(el.getBoundingClientRect()) < d(best.getBoundingClientRect()) ? el : best
    })
}

const bulkTrashOpen = ref(false)

function onKeydown(e: KeyboardEvent) {
  const target = e.target as HTMLElement | null
  if (!target || e.defaultPrevented || previewId.value) return
  if (target !== document.body && !workspace.value?.contains(target)) return
  if (target.closest('input, textarea, select, [contenteditable="true"], [role="menu"], [role="listbox"]')) return
  const mod = e.ctrlKey || e.metaKey
  if (mod && e.key.toLowerCase() === 'a') {
    selection.selectAll()
  }
  else if (e.key === 'Escape' && selection.size.value) {
    selection.clear()
  }
  else if (e.key === 'Delete' && selection.size.value) {
    bulkTrashOpen.value = true
  }
  else {
    const item = target.closest<HTMLElement>('[data-file-id]')
    const id = item?.dataset.fileId
    if (!item || !id) return
    if (e.key === 'Enter') {
      openPreview(id)
    }
    else if (e.key === ' ') {
      spaceDown = true
      if (e.shiftKey) selection.range(id, true)
      else selection.toggle(id)
    }
    else if (e.key.startsWith('Arrow')) {
      const next = neighbour(item, e.key)
      const nextId = next?.dataset.fileId
      if (!next || !nextId) return
      next.focus()
      next.scrollIntoView({ block: 'nearest' })
      if (e.shiftKey) selection.range(nextId, mod)
      else if (!mod) {
        selection.only(nextId)
        inspectorOpen.value = true
      }
    }
    else {
      return
    }
  }
  e.preventDefault()
}
function onKeyup(e: KeyboardEvent) {
  if (e.key === ' ') setTimeout(() => { spaceDown = false })
}
onMounted(() => {
  window.addEventListener('keydown', onKeydown)
  window.addEventListener('keyup', onKeyup)
})
onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
  window.removeEventListener('keyup', onKeyup)
})

function dragFiles(e: DragEvent, f: FileItem) {
  drag.startFile(e, selection.has(f.id) && multi.value ? selectedFiles.value : [f])
}

function folderName(id: string | null) {
  return id ? byId.value.get(id)?.name ?? t('files.title') : t('files.title')
}

const nameDialog = ref<{ mode: 'create', parentId: string | null, moveIds?: string[] } | { mode: 'rename', folder: Folder } | null>(null)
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
    if (dialog.mode === 'create' && dialog.moveIds) {
      const folder = await createFolder(name, dialog.parentId)
      nameDialog.value = null
      await moveFilesTo(dialog.moveIds, folder.id).catch(async (e) => {
        toast.add({ title: t('move.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
        await load()
      })
      return
    }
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

type MoveTarget = { kind: 'folder', folder: Folder } | { kind: 'file', file: FileItem } | { kind: 'files', ids: string[] }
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
  if (multi.value && selection.has(f.id)) {
    const n = selection.size.value
    return [[
      { label: t('bulk.moveFiles', { n }, n), icon: 'i-lucide-folder-input', onSelect: bulkMove },
    ], [
      { label: t('bulk.trashFiles', { n }, n), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { bulkTrashOpen.value = true } },
    ]]
  }
  return [[
    { label: t('preview.open'), icon: 'i-lucide-eye', onSelect: () => openPreview(f.id) },
    ...(f.folderId !== folderId.value ? [{ label: t('files.openFolder'), icon: 'i-lucide-folder-open', onSelect: () => openContainingFolder(f) }] : []),
    { label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => { moving.value = { kind: 'file', file: f } } },
    ...(f.automation?.runId ? [{ label: t('files.automation.viewRun'), icon: 'i-lucide-workflow', to: `/automations/runs/${f.automation.runId}` }] : []),
  ]]
}

async function moveFile(file: Pick<FileItem, 'id' | 'name' | 'revision'>, destination: string | null) {
  const detail = await api<FileDetail>(`/api/v1/files/${file.id}/move`, { method: 'POST', body: { folderId: destination, revision: file.revision } })
  onMoved(detail)
}

async function moveFilesTo(ids: string[], destination: string | null) {
  const result = await api<BulkResult>('/api/v1/files/bulk', { method: 'POST', body: { action: 'move', ids, folderId: destination } })
  bulkToast(toast, t, result, t('move.moved', { name: folderName(destination) }), t('bulk.files', { n: result.succeeded }, result.succeeded))
  await afterBulk()
}

async function moveToNew(name: string) {
  moveBusy.value = true
  let folder: Folder
  try {
    folder = await createFolder(name, folderId.value)
  }
  catch (e) {
    toast.add({ title: t('move.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    moveBusy.value = false
    return
  }
  moveBusy.value = false
  await moveTo(folder.id)
}

async function moveTo(destination: string | null) {
  const target = moving.value
  if (!target) return
  moveBusy.value = true
  try {
    if (target.kind === 'files') {
      moving.value = null
      await moveFilesTo(target.ids, destination)
      return
    }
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
watch(drag.movedMany, () => { afterBulk() })
watch(drag.failed, () => { load() })

function onFolderDragOver(e: DragEvent, id: string | null) {
  if (drag.over(e, id)) dropTarget.value = id ?? 'root'
}

function onFolderDrop(e: DragEvent, id: string | null) {
  dropTarget.value = null
  drag.drop(e, id)
}

async function afterBulk() {
  await Promise.all([load(), refreshFolders().catch(() => {}), refreshTags().catch(() => {})])
  await pruneSelection()
}

const bulkBusy = ref(false)
async function runBulk(body: Record<string, unknown>) {
  bulkBusy.value = true
  try {
    return await api<BulkResult>('/api/v1/files/bulk', { method: 'POST', body: { ids: [...selection.ids.value], ...body } })
  }
  catch (e) {
    toast.add({ title: t('bulk.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    await afterBulk()
    return null
  }
  finally {
    bulkBusy.value = false
  }
}

const commonFolder = computed(() => {
  const folders = new Set(selectedFiles.value.map(f => f.folderId))
  return folders.size === 1 && selectedFiles.value.length === selection.size.value ? [...folders][0]! : undefined
})

function bulkMove() {
  moving.value = { kind: 'files', ids: [...selection.ids.value] }
}

const tagSearch = ref('')
const tagMenuOpen = ref(false)
watch(tagMenuOpen, (v) => { if (v) tagSearch.value = '' })

function tagState(id: string) {
  const known = selectedFiles.value
  const count = known.filter(f => f.tags.some(tag => tag.id === id)).length
  if (!count) return 'none'
  return count === known.length && known.length === selection.size.value ? 'all' : 'some'
}

async function bulkTag(name: string) {
  const result = await runBulk({ action: 'tag', tag: name })
  if (!result) return
  bulkToast(toast, t, result, t('bulk.tagged', { name: result.tag?.name ?? name }), t('bulk.files', { n: result.succeeded }, result.succeeded))
  await afterBulk()
}

async function bulkUntag(tag: Tag) {
  const result = await runBulk({ action: 'untag', tagId: tag.id })
  if (!result) return
  bulkToast(toast, t, result, t('bulk.untagged', { name: tag.name }), t('bulk.files', { n: result.succeeded }, result.succeeded))
  await afterBulk()
}

const tagGroups = computed(() => {
  const term = tagSearch.value.trim()
  const exact = allTags.value.some(tag => tag.name.toLocaleLowerCase() === term.toLocaleLowerCase())
  const states = allTags.value.map(tag => ({ tag, state: tagState(tag.id) }))
  const pick = (action: () => void) => () => {
    tagMenuOpen.value = false
    action()
  }
  return [
    ...(term && !exact
      ? [{ id: 'create', ignoreFilter: true, items: [{ label: t('bulk.createTag', { name: term }), icon: 'i-lucide-plus', onSelect: pick(() => bulkTag(term)) }] }]
      : []),
    {
      id: 'add',
      label: t('bulk.addTag'),
      items: states.filter(s => s.state !== 'all').map(({ tag, state }) => ({
        label: tag.name,
        icon: 'i-lucide-plus',
        suffix: state === 'some' ? t('bulk.onSome') : undefined,
        onSelect: pick(() => bulkTag(tag.name)),
      })),
    },
    {
      id: 'remove',
      label: t('bulk.removeTag'),
      items: states.filter(s => s.state !== 'none').map(({ tag, state }) => ({
        label: tag.name,
        icon: 'i-lucide-minus',
        suffix: state === 'all' ? t('bulk.onAll') : t('bulk.onSome'),
        onSelect: pick(() => bulkUntag(tag)),
      })),
    },
  ]
})

const bulkShares = computed(() => selectedFiles.value.filter(f => f.shareUrl).length)

async function bulkTrash() {
  const ids = [...selection.ids.value]
  const result = await runBulk({ action: 'trash' })
  bulkTrashOpen.value = false
  if (!result) return
  const trashed = result.trashed !== false
  const restorable = result.items.filter(i => i.ok).map(i => i.id)
  bulkToast(
    toast, t, result,
    t(trashed ? 'bulk.trashed' : 'bulk.deleted', { n: result.succeeded }, result.succeeded),
    trashed ? t('bulk.trashedHelp') : '',
    trashed ? [{ label: t('files.undo'), onClick: () => { undoTrash(restorable) } }] : undefined,
  )
  selection.replace(ids.filter(id => !restorable.includes(id)))
  await afterBulk()
}

async function undoTrash(ids: string[]) {
  try {
    const result = await api<BulkResult>('/api/v1/trash/bulk', { method: 'POST', body: { action: 'restore', ids } })
    bulkToast(toast, t, result, t('bulk.restored', { n: result.succeeded }, result.succeeded), t('trash.restoredHelp'))
    await afterBulk()
  }
  catch (e) {
    toast.add({ title: t('files.restoreError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const manualWorkflows = ref<WorkflowItem[] | null>(null)
watch(() => selection.size.value > 0, async (any) => {
  if (!any || manualWorkflows.value) return
  manualWorkflows.value = (await api<{ items: WorkflowItem[] }>('/api/v1/workflows').catch(() => ({ items: [] }))).items
    .filter(w => w.enabled && w.triggerType?.startsWith('avenvail.core.manual@'))
})

async function runWorkflow(workflow: WorkflowItem) {
  try {
    const result = await api<{ runs: { fileId: string, runId: string }[], skipped: string[] }>(`/api/v1/workflows/${workflow.id}/runs`, { method: 'POST', body: { fileIds: [...selection.ids.value] } })
    automation.markRunning(result.runs.map(r => r.fileId))
    toast.add({
      title: t('automations.started', { n: result.runs.length, name: workflow.name }, result.runs.length),
      description: result.skipped.length ? t('automations.skipped', result.skipped.length) : undefined,
      color: 'success',
      icon: 'i-lucide-check',
      actions: [{ label: t('automations.viewRuns'), color: 'neutral', variant: 'outline', to: `/automations/${workflow.id}?tab=runs` }],
    })
  }
  catch (e) {
    toast.add({ title: t('automations.runError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const bulkMenu = computed(() => [[
  { label: t('bulk.selectLoaded', { n: files.value.length }, files.value.length), icon: 'i-lucide-check-check', onSelect: () => selection.selectAll() },
  { label: t('bulk.clear'), icon: 'i-lucide-x', kbds: ['escape'], onSelect: () => selection.clear() },
], [
  { label: t('files.upload'), icon: 'i-lucide-upload', onSelect: () => picker.value?.click() },
  { label: t('folders.new'), icon: 'i-lucide-folder-plus', onSelect: () => { nameDialog.value = { mode: 'create', parentId: folderId.value } } },
  { label: t('move.toNew'), icon: 'i-lucide-folder-input', onSelect: () => { nameDialog.value = { mode: 'create', parentId: folderId.value, moveIds: [...selection.ids.value] } } },
  ...(manualWorkflows.value?.length
    ? [{ label: t('automations.runOnFiles'), icon: 'i-lucide-workflow', children: manualWorkflows.value.map(w => ({ label: w.name, onSelect: () => runWorkflow(w) })) }]
    : []),
], [
  { label: t('bulk.trashFiles', { n: selection.size.value }, selection.size.value), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { bulkTrashOpen.value = true } },
]])

function hasMatchReasons(f: FileItem) {
  return !!f.matches?.some(m => m.kind !== 'name')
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
          <div v-if="selection.size.value" class="flex items-center gap-1" role="toolbar" :aria-label="t('bulk.toolbar')" data-testid="bulk-bar">
            <span class="px-2 text-sm font-medium text-highlighted tabular-nums whitespace-nowrap" data-testid="bulk-count" aria-live="polite">
              {{ t('bulk.selected', { n: selection.size.value }, selection.size.value) }}
            </span>
            <UButton icon="i-lucide-folder-input" color="neutral" variant="ghost" :disabled="bulkBusy" :aria-label="t('move.action')" data-testid="bulk-move" @click="bulkMove">
              <span class="hidden md:inline">{{ t('move.action') }}</span>
            </UButton>
            <UPopover v-model:open="tagMenuOpen" :content="{ align: 'end' }">
              <UButton icon="i-lucide-tags" color="neutral" variant="ghost" :disabled="bulkBusy" :aria-label="t('bulk.manageTags')" data-testid="bulk-tag">
                <span class="hidden md:inline">{{ t('bulk.manageTags') }}</span>
              </UButton>
              <template #content>
                <UCommandPalette
                  v-model:search-term="tagSearch"
                  :groups="tagGroups"
                  :placeholder="t('bulk.tagSearch')"
                  :fuse="{ resultLimit: 50 }"
                  class="w-64 max-h-72"
                  data-testid="bulk-tag-menu"
                >
                  <template #empty>
                    {{ t('bulk.noTags') }}
                  </template>
                </UCommandPalette>
              </template>
            </UPopover>
            <UDropdownMenu :items="bulkMenu" :content="{ align: 'end' }">
              <UButton icon="i-lucide-ellipsis" color="neutral" variant="ghost" :aria-label="t('bulk.moreActions')" data-testid="bulk-more" />
            </UDropdownMenu>
            <UTooltip :text="t('bulk.clear')" :kbds="['escape']">
              <UButton icon="i-lucide-x" color="neutral" variant="ghost" :aria-label="t('bulk.clear')" data-testid="bulk-clear" @click="selection.clear()" />
            </UTooltip>
          </div>
          <template v-else>
            <UButton
              icon="i-lucide-folder-plus" color="neutral" variant="outline"
              :aria-label="t('folders.new')" @click="nameDialog = { mode: 'create', parentId: folderId }"
            >
              <span class="hidden sm:inline">{{ t('folders.new') }}</span>
            </UButton>
            <UButton icon="i-lucide-upload" @click="picker?.click()">
              {{ t('files.upload') }}
            </UButton>
          </template>
        </template>
      </UDashboardNavbar>

    </template>

    <template #body>
      <input ref="picker" type="file" multiple class="hidden" data-testid="file-input" @change="onPick">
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

      <div ref="workspace" class="flex-1 min-w-0 overflow-y-auto p-4 sm:p-6 [--workspace-pad:1rem] sm:[--workspace-pad:1.5rem] flex flex-col gap-4" :class="{ 'pb-40 sm:pb-40': uploads.jobs.value.length }" :style="gutter ? { paddingInlineEnd: `max(0px, calc(var(--workspace-pad) - ${gutter}px))` } : undefined" @dblclick="onDoubleClick">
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
            class="w-full sm:w-auto sm:flex-1 sm:min-w-44 sm:max-w-md" :ui="{ base: 'ring-default' }" data-testid="file-search"
          />
          <UPopover v-model:open="builderOpen" :content="{ align: 'start' }">
            <UButton icon="i-lucide-list-filter" color="neutral" variant="outline" :label="t('search.filters')" data-testid="filters-button">
              <template v-if="filterParts.length" #trailing>
                <UBadge :label="String(filterParts.length)" size="sm" color="neutral" variant="soft" class="tabular-nums" />
              </template>
            </UButton>
            <template #content>
              <FilesFilterBuilder ref="builder" :q="parsed.q" :parts="parsed.parts" @change="search = $event" />
            </template>
          </UPopover>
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
          <UFieldGroup v-for="part in filterParts" :key="`${part.start}-${part.length}`" size="xs" class="max-w-full" data-testid="filter-chip">
            <UButton
              :color="part.problem ? 'error' : 'neutral'" variant="outline" :icon="part.problem ? 'i-lucide-circle-alert' : undefined" class="min-w-0 max-w-64"
              :title="part.problem ? problemText(part.problem) : undefined"
              :aria-label="part.problem ? `${chipLabel(part)}: ${problemText(part.problem)}` : t('search.editFilter', { filter: chipLabel(part) })"
              @click="builderOpen = true"
            >
              <span class="truncate">{{ chipLabel(part) }}</span>
            </UButton>
            <UButton
              :color="part.problem ? 'error' : 'neutral'" variant="outline" icon="i-lucide-x" :aria-label="t('search.removeChip', { filter: chipLabel(part) })"
              data-testid="filter-chip-remove" @click="removePart(part)"
            />
          </UFieldGroup>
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

      <div v-if="liveList.incoming.value.length && !error" class="sticky top-0 z-10 flex justify-center -my-2 pointer-events-none">
        <UButton
          size="sm" color="neutral" variant="outline" icon="i-lucide-arrow-up" class="pointer-events-auto shadow-sm bg-default" data-testid="new-files"
          @click="showNewFiles"
        >
          {{ t('files.newFiles', { n: liveList.incoming.value.length }, liveList.incoming.value.length) }}
        </UButton>
      </div>

      <h3 v-if="subfolders.length && (files.length || processing.length) && !error" class="text-sm font-medium text-muted -mb-2">
        {{ t('files.title') }}
      </h3>
      <UEmpty
        v-if="invalidSearch.length" icon="i-lucide-circle-alert" :title="t('search.invalidTitle')" :description="invalidSearch.join(' ')"
        :actions="[{ label: t('files.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]" class="py-16" data-testid="search-invalid"
      />
      <UAlert v-else-if="error" color="error" variant="subtle" :title="t('files.loadError')" :description="problemMessage(error)">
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
        <li v-for="f in files" :key="f.id" class="group relative">
          <UContextMenu :items="fileMenu(f)">
            <button
              type="button" class="relative w-full text-start rounded-lg border overflow-hidden bg-default transition-[border-color,box-shadow] focus-visible:outline-3 select-none"
              :class="selection.has(f.id) ? 'border-primary' : 'border-default hover:border-accented hover:shadow-md'"
              :aria-current="selectedId === f.id || undefined"
              :aria-pressed="selection.has(f.id)"
              :data-file-id="f.id"
              draggable="true"
              data-testid="file-card"
              @dragstart="dragFiles($event, f)"
              @click="onItemClick($event, f)"
             
            >
              <div class="relative aspect-[4/3] overflow-hidden">
                <FilesFileThumb :file="f" />
                <FilesAutomationBadge v-if="f.automation" :status="f.automation" overlay class="absolute top-2 end-2" />
              </div>
              <div class="h-14 px-3 flex items-center gap-2 border-t border-default">
                <div class="min-w-0 flex-1">
                  <p class="truncate text-default" :class="{ 'text-highlighted font-medium': selection.has(f.id) }" :title="f.name">
                    {{ f.name }}
                  </p>
                  <FilesSearchSnippet v-if="hasMatchReasons(f)" :matches="f.matches!" />
                  <p v-else-if="locations.get(f.id)" class="text-meta text-muted tabular-nums truncate" :title="locations.get(f.id)!.full" data-testid="file-location">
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
          <UCheckbox
            :model-value="selection.has(f.id)"
            :aria-label="t('bulk.selectFile', { name: f.name })"
            class="absolute top-1 start-1 z-10"
            :class="selection.has(f.id) || multi ? '' : 'pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:focus-within:opacity-100'"
            :ui="{
              base: 'relative size-6 ring-0 bg-transparent before:absolute before:inset-1 before:rounded-sm before:bg-default before:shadow-xs before:ring before:ring-inset before:ring-accented',
              indicator: 'relative size-4 m-1 rounded-sm',
            }"
            data-testid="file-check"
            @click.capture="checkShift = $event.shiftKey"
            @update:model-value="onCheck(f.id)"
          />
        </li>
      </ul>

      <div v-else-if="files.length" class="shrink-0 border border-default rounded-md overflow-x-auto">
        <table class="w-full" data-testid="file-list">
          <thead class="text-muted text-meta text-start bg-muted">
            <tr class="border-b border-default">
              <th class="w-px ps-3 py-2">
                <UCheckbox
                  :model-value="selection.size.value > 0 && files.every(f => selection.has(f.id)) ? true : selection.size.value > 0 ? 'indeterminate' : false"
                  :aria-label="t('bulk.selectAll')"
                  data-testid="select-all"
                  @update:model-value="files.every(f => selection.has(f.id)) ? selection.clear() : selection.selectAll()"
                />
              </th>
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
              <tr
                class="h-12 cursor-pointer select-none" :class="selection.has(f.id) ? 'bg-elevated' : 'hover:bg-elevated/50'" :aria-current="selectedId === f.id || undefined"
                draggable="true" @dragstart="dragFiles($event, f)" @click="onItemClick($event, f)"
              >
                <td class="w-px ps-3 py-2" @click.stop>
                  <UCheckbox
                    :model-value="selection.has(f.id)"
                    :aria-label="t('bulk.selectFile', { name: f.name })"
                    data-testid="file-check"
                    @click.capture="checkShift = $event.shiftKey"
                    @update:model-value="onCheck(f.id)"
                  />
                </td>
                <td class="px-3 py-2 max-w-0 min-w-40 w-1/2">
                  <button type="button" class="flex items-center gap-2 min-w-0 w-full text-start focus-visible:outline-2 focus-visible:outline-primary rounded-sm" :data-file-id="f.id" :aria-pressed="selection.has(f.id)" @click.stop="onItemClick($event, f)">
                    <UIcon :name="fileIcon(f.mimeType)" class="size-4 shrink-0 text-muted" />
                    <span v-if="hasMatchReasons(f)" class="min-w-0 flex-1">
                      <span class="block truncate" :title="f.name">{{ f.name }}</span>
                      <FilesSearchSnippet :matches="f.matches!" />
                    </span>
                    <span v-else class="truncate" :title="f.name">{{ f.name }}</span>
                    <FilesAutomationBadge v-if="f.automation" :status="f.automation" />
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
                      v-for="tag in f.tags.slice(0, 3)" :key="tag.id" :to="{ path: '/', query: { ...(folderId ? { folder: folderId } : {}), q: `tag:${quoteSearchValue(tag.name)}` } }"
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
          <FileDetail v-if="selectedId" :id="selectedId" :automation="selectedFiles[0]?.automation" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="inspectorOpen = false" @preview="openPreview(selectedId)" />
        </template>
      </USlideover>

      <FilesUploadQueue :uploads="uploads" @open="selectedId = $event" />

      <FilesFolderNameDialog
        v-model:open="nameDialogOpen"
        :title="t(nameDialog?.mode === 'rename' ? 'folders.renameTitle' : nameDialog?.moveIds ? 'move.toNewTitle' : 'folders.newTitle')"
        :submit-label="t(nameDialog?.mode === 'rename' ? 'folders.rename' : nameDialog?.moveIds ? 'move.toNewSubmit' : 'folders.create')"
        :initial="nameDialog?.mode === 'rename' ? nameDialog.folder.name : ''"
        :error="nameError"
        :busy="nameBusy"
        @submit="submitName"
      />

      <FilesMoveDialog
        v-model:open="moveOpen"
        :title="t('move.title')"
        :description="moving?.kind === 'folder' ? moving.folder.name : moving?.kind === 'files' ? t('bulk.files', { n: moving.ids.length }, moving.ids.length) : moving?.file.name"
        :current-id="moving?.kind === 'folder' ? moving.folder.parentId : moving?.kind === 'files' ? commonFolder : moving?.file.folderId ?? null"
        :blocked="moving?.kind === 'folder' ? subtree(moving.folder.id) : undefined"
        :busy="moveBusy"
        :create-in="moving?.kind === 'folder' ? undefined : folderId"
        @select="moveTo"
        @create="moveToNew"
      />

      <UModal v-model:open="bulkTrashOpen" :title="t((info?.trashRetentionDays ?? 0) > 0 ? 'bulk.trashTitle' : 'bulk.deleteTitle', { n: selection.size.value }, selection.size.value)">
        <template #body>
          <div class="text-sm space-y-2">
            <p>
              {{ (info?.trashRetentionDays ?? 0) > 0
                ? t('bulk.trashBody', { days: info?.trashRetentionDays }, info?.trashRetentionDays ?? 0)
                : t('bulk.deleteBody', { n: selection.size.value }, selection.size.value) }}
            </p>
            <p v-if="bulkShares">
              {{ t((info?.trashRetentionDays ?? 0) > 0 ? 'bulk.trashLinks' : 'bulk.deleteLinks', { n: bulkShares }, bulkShares) }}
            </p>
          </div>
        </template>
        <template #footer>
          <div class="flex w-full justify-end gap-2">
            <UButton color="neutral" variant="ghost" @click="bulkTrashOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" :loading="bulkBusy" data-testid="bulk-trash-confirm" @click="bulkTrash">
              {{ (info?.trashRetentionDays ?? 0) > 0 ? t('fileDetail.moveToTrash') : t('bulk.deleteForGood') }}
            </UButton>
          </div>
        </template>
      </UModal>

      <FilesFilePreview v-if="previewId" :id="previewId" :items="previewItems" @navigate="openPreview" @close="closePreview" @details="previewDetails" />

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
    v-if="wide && inspectorOpen && (selectedId || multi)"
    id="file-inspector"
    :default-size="22.5"
    :min-size="20"
    :max-size="36"
    resizable
    :ui="{ body: 'p-0 sm:p-0 gap-0 sm:gap-0' }"
  >
    <template #body>
      <FilesSelectionSummary v-if="multi" :files="selectedFiles" :count="selection.size.value" @close="inspectorOpen = false" @remove="selection.toggle($event)" />
      <FileDetail v-else-if="selectedId" :id="selectedId" :automation="selectedFiles[0]?.automation" closable @changed="onChanged" @moved="onMoved" @deleted="onDeleted" @close="inspectorOpen = false" @preview="openPreview(selectedId)" />
    </template>
  </UDashboardPanel>
</template>
