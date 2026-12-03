<script setup lang="ts">
const props = defineProps<{ id: string, closable?: boolean, automation?: FileAutomationStatus | null }>()
const emit = defineEmits<{ changed: [file: FileDetail], moved: [file: FileDetail], deleted: [file: FileDetail, trashed: boolean], close: [], preview: [] }>()

const { t } = useI18n()
const toast = useToast()
const file = ref<FileDetail | null>(null)
const loadError = ref<string | null>(null)
const textPreview = ref<string | null>(null)

const previewBytes = 64 * 1024

async function load() {
  loadError.value = null
  try {
    file.value = await api<FileDetail>(`/api/v1/files/${props.id}`)
    loadText()
  }
  catch (e) {
    file.value = null
    loadError.value = problemMessage(e)
  }
}

async function loadText() {
  textPreview.value = null
  const f = file.value
  if (!f || !isText(f.mimeType)) return
  const text = await textSnippet(f.id, f.contentUrl, previewBytes)
  if (file.value?.id === f.id) textPreview.value = text
}

watch(() => props.id, load, { immediate: true })

const previewFailed = computed(() => file.value?.processing.find(r => r.state === 'failed') ?? null)
const previewPending = computed(() => file.value?.processing.some(r => r.state === 'queued') ?? false)
const reprocessing = ref(false)

const live = useLiveEvents()
let pollTimer: ReturnType<typeof setTimeout> | undefined
let polls = 0
watch([previewPending, live.connected], ([pending, connected]) => {
  clearTimeout(pollTimer)
  if (!pending) {
    polls = 0
    return
  }
  if (connected || polls++ >= 24) return
  pollTimer = setTimeout(async () => {
    const id = props.id
    try {
      const fresh = await api<FileDetail>(`/api/v1/files/${id}`)
      if (file.value?.id === id) file.value = fresh
      if (!fresh.processing.some(r => r.state === 'queued')) emit('changed', fresh)
    }
    catch { /* the next load shows the error */ }
  }, 5000)
}, { immediate: true })
onBeforeUnmount(() => clearTimeout(pollTimer))

const runs = computed(() => file.value?.runs ?? [])
const runsKey = computed(() => automationKey(automationOf(runs.value)))

async function refresh(notify: boolean) {
  const id = props.id
  const before = file.value
  try {
    const fresh = await api<FileDetail>(`/api/v1/files/${id}`)
    if (file.value?.id !== id) return
    file.value = fresh
    if (before?.revision !== fresh.revision) loadText()
    if (notify) emit('changed', fresh)
  }
  catch { /* the next load shows the error */ }
}

watch(() => automationKey(props.automation), (key) => {
  if (file.value?.id === props.id && key !== runsKey.value) refresh(false)
})

let runTimer: ReturnType<typeof setTimeout> | undefined
let runDelay = 2000

function pollRuns() {
  clearTimeout(runTimer)
  if (live.connected.value || !runsKey.value.startsWith('running')) return
  const id = props.id
  runTimer = setTimeout(async () => {
    try {
      const status = (await fetchAutomation([id])).get(id)
      if (props.id !== id) return
      if (automationKey(status) !== runsKey.value) await refresh(true)
    }
    catch { /* try again on the next poll */ }
    runDelay = Math.min(runDelay * 1.5, 5000)
    pollRuns()
  }, runDelay)
}

watch([() => props.id, runsKey, live.connected], () => {
  runDelay = 2000
  pollRuns()
}, { immediate: true })
onBeforeUnmount(() => clearTimeout(runTimer))

let staleWhileRenaming = false
function liveRefresh() {
  if (!file.value || file.value.id !== props.id) return
  if (renaming.value) {
    staleWhileRenaming = true
    return
  }
  refresh(false)
}
const mentions = (change: LiveChange) => change.fileIds?.includes(props.id) ?? false
live.on('files.changed', (change) => { if (mentions(change)) liveRefresh() })
live.on('runs.changed', (change) => { if (mentions(change)) liveRefresh() })
live.on('files.removed', (change) => {
  if (!mentions(change) || file.value?.id !== props.id) return
  file.value = null
  loadError.value = t('fileDetail.removed')
})
live.onResync(liveRefresh)

function runIcon(run: FileRunItem) {
  if (isRunningState(run.state)) return { name: 'i-lucide-loader-circle', class: 'text-muted animate-spin motion-reduce:animate-none' }
  if (run.state === 'needs_attention') return { name: 'i-lucide-hand', class: 'text-warning' }
  return { name: 'i-lucide-circle-alert', class: 'text-error' }
}

async function reprocess() {
  const f = file.value
  if (!f) return
  reprocessing.value = true
  try {
    file.value = await api<FileDetail>(`/api/v1/files/${f.id}/reprocess`, { method: 'POST' })
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    reprocessing.value = false
  }
}

const kind = computed(() => previewKind(file.value?.mimeType ?? ''))

const { tags: allTags, refresh: refreshTags } = useTags()
onMounted(() => { refreshTags().catch(() => {}) })
const tagItems = computed(() => allTags.value.map(tag => tag.name))
const tagBusy = ref(false)
const tagModel = computed({
  get: () => file.value?.tags.map(tag => tag.name) ?? [],
  set: (names: string[]) => { setTags(names) },
})

async function setTags(names: string[]) {
  const f = file.value
  if (!f) return
  const removed = f.tags.filter(tag => !names.includes(tag.name))
  const added = names.filter(name => !f.tags.some(tag => tag.name.toLocaleUpperCase() === name.trim().toLocaleUpperCase()))
  if (!removed.length && !added.length) return
  tagBusy.value = true
  try {
    let tags = f.tags
    for (const tag of removed) {
      tags = (await api<{ tags: TagRef[] }>(`/api/v1/files/${f.id}/tags/${tag.id}`, { method: 'DELETE' })).tags
    }
    for (const name of added) {
      tags = (await api<{ tags: TagRef[] }>(`/api/v1/files/${f.id}/tags`, { method: 'POST', body: { name } })).tags
    }
    f.tags = tags
    emit('changed', f)
  }
  catch (e) {
    toast.add({ title: t('fileDetail.tagError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    await load()
  }
  finally {
    tagBusy.value = false
    refreshTags().catch(() => {})
  }
}

function onCreateTag(name: string) {
  setTags([...tagModel.value, name])
}

const activeShares = computed(() => file.value?.shares.filter(s => s.active) ?? [])
const shares = computed(() => [...(file.value?.shares ?? [])].reverse())
const showRevoked = ref(false)
const revokedCount = computed(() => shares.value.filter(s => s.revokedAt).length)
const visibleShares = computed(() => showRevoked.value ? shares.value : shares.value.filter(s => !s.revokedAt))
watch(() => props.id, () => { showRevoked.value = false })

const renaming = ref(false)
watch(renaming, (now) => {
  if (now || !staleWhileRenaming) return
  staleWhileRenaming = false
  liveRefresh()
})
const newName = ref('')
const renameError = ref<string | null>(null)
const conflict = ref(false)
const saving = ref(false)

function startRename() {
  newName.value = file.value?.name ?? ''
  renameError.value = null
  conflict.value = false
  renaming.value = true
}

async function rename() {
  const f = file.value
  if (!f) return
  if (newName.value.trim() === f.name) {
    renaming.value = false
    return
  }
  saving.value = true
  renameError.value = null
  conflict.value = false
  try {
    file.value = await api<FileDetail>(`/api/v1/files/${f.id}`, { method: 'PATCH', body: { name: newName.value, revision: f.revision } })
    renaming.value = false
    emit('changed', file.value)
  }
  catch (e) {
    conflict.value = (e as { status?: number }).status === 409
    renameError.value = problemMessage(e)
  }
  finally {
    saving.value = false
  }
}

async function reloadAfterConflict() {
  await load()
  if (file.value) {
    emit('changed', file.value)
    newName.value = file.value.name
  }
  conflict.value = false
  renameError.value = null
}

const shareOpen = ref(false)

function onShareCreated(share: Share) {
  const f = file.value
  if (!f) return
  f.shares.push(share)
  emit('changed', f)
}

const revoking = ref<Share | null>(null)
const revokeOpen = computed({
  get: () => !!revoking.value,
  set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
  const share = revoking.value
  const f = file.value
  if (!share || !f) return
  try {
    await api(`/api/v1/shares/${share.id}`, { method: 'DELETE' })
    share.active = false
    share.revokedAt = new Date().toISOString()
    emit('changed', f)
    toast.add({ title: t('fileDetail.linkRevoked'), color: 'success', icon: 'i-lucide-check' })
  }
  catch (e) {
    toast.add({ title: t('fileDetail.revokeLinkError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    revoking.value = null
  }
}

const { path } = useFolders()
const folderPath = computed(() => path(file.value?.folderId ?? null))
const moveOpen = ref(false)
const moving = ref(false)

async function moveTo(destination: string | null) {
  const f = file.value
  if (!f) return
  moving.value = true
  try {
    file.value = await api<FileDetail>(`/api/v1/files/${f.id}/move`, { method: 'POST', body: { folderId: destination, revision: f.revision } })
    moveOpen.value = false
    const name = destination ? path(destination).at(-1)?.name : t('files.title')
    toast.add({ title: t('move.moved', { name }), description: f.name, color: 'success', icon: 'i-lucide-check' })
    emit('moved', file.value)
  }
  catch (e) {
    toast.add({ title: t('move.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    moving.value = false
  }
}

const { data: info } = useAsyncData('instance', () => api<InstanceInfo>('/api/v1/instance'))
const retentionDays = computed(() => info.value?.trashRetentionDays ?? 0)
const deleteOpen = ref(false)
const deleting = ref(false)

async function remove() {
  const f = file.value
  if (!f) return
  deleting.value = true
  try {
    await api(`/api/v1/files/${f.id}`, { method: 'DELETE' })
    deleteOpen.value = false
    emit('deleted', f, retentionDays.value > 0)
  }
  catch (e) {
    toast.add({ title: t('fileDetail.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    deleting.value = false
  }
}

const copy = useCopyLink()

const actions = computed(() => [
  [
    { label: t('preview.open'), icon: 'i-lucide-eye', onSelect: () => emit('preview') },
    { label: t('fileDetail.rename'), icon: 'i-lucide-pencil', onSelect: startRename },
    { label: t('move.action'), icon: 'i-lucide-folder-input', onSelect: () => { moveOpen.value = true } },
    ...(file.value?.processing.length ? [{ label: t('fileDetail.regeneratePreview'), icon: 'i-lucide-refresh-cw', onSelect: reprocess }] : []),
  ],
  [
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { deleteOpen.value = true } },
  ],
])
</script>

<template>
  <div class="flex flex-col min-h-full" data-testid="file-detail">
    <header class="sticky top-0 z-10 flex items-center gap-1 h-(--ui-header-height) shrink-0 px-4 border-b border-default bg-default">
      <form v-if="file && renaming" class="flex flex-1 items-center gap-1 min-w-0" @submit.prevent="rename">
        <UInput v-model="newName" :aria-label="t('fileDetail.fileName')" required maxlength="255" size="sm" class="flex-1 min-w-0" autofocus @keydown.esc="renaming = false" />
        <UButton type="submit" size="sm" :loading="saving">
          {{ t('common.save') }}
        </UButton>
        <UButton size="sm" color="neutral" variant="ghost" @click="renaming = false">
          {{ t('common.cancel') }}
        </UButton>
      </form>
      <template v-else>
        <UTooltip :text="file?.name" :disabled="!file" :content="{ align: 'start' }" class="flex-1 min-w-0">
          <h2 class="flex-1 min-w-0 truncate font-semibold text-highlighted" data-testid="file-name">
            {{ file?.name ?? t('files.detailsTitle') }}
          </h2>
        </UTooltip>
        <UDropdownMenu v-if="file" :items="actions" :content="{ align: 'end' }">
          <UButton icon="i-lucide-ellipsis" color="neutral" variant="ghost" size="sm" :aria-label="t('fileDetail.actions')" />
        </UDropdownMenu>
      </template>
      <UButton v-if="closable" icon="i-lucide-x" color="neutral" variant="ghost" size="sm" :aria-label="t('files.closeDetails')" @click="emit('close')" />
    </header>

    <div v-if="loadError" class="p-4">
      <UAlert color="error" variant="subtle" :title="t('fileDetail.loadError')" :description="loadError" />
    </div>
    <div v-else-if="file" class="p-4 flex flex-col gap-4">
      <UAlert v-if="renameError" color="error" variant="subtle" :title="renameError" icon="i-lucide-circle-alert">
        <template v-if="conflict" #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="reloadAfterConflict">
            {{ t('common.reload') }}
          </UButton>
        </template>
      </UAlert>

      <div class="rounded-lg border border-default bg-elevated overflow-hidden grid place-items-center min-h-32">
        <button
          v-if="kind === 'image' && !previewFailed" type="button" class="group relative w-full cursor-zoom-in focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
          :aria-label="t('fileDetail.openPreview')" @click="emit('preview')"
        >
          <img :src="file.thumbnailUrl ?? file.contentUrl" :alt="file.name" class="max-h-[280px] w-full object-contain">
          <span class="absolute top-2 end-2 grid place-items-center size-7 rounded-md bg-default/90 text-default shadow-sm ring ring-default pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-visible:opacity-100 transition-opacity">
            <UIcon name="i-lucide-maximize-2" class="size-4" />
          </span>
        </button>
        <video v-else-if="kind === 'video'" :src="file.contentUrl" controls preload="metadata" class="max-h-[280px] w-full" />
        <audio v-else-if="kind === 'audio'" :src="file.contentUrl" controls preload="metadata" class="w-full p-4" />
        <pre v-else-if="kind === 'text' && textPreview !== null" class="w-full max-h-[280px] overflow-auto p-3 text-code whitespace-pre-wrap break-all">{{ textPreview }}<template v-if="file.size > previewBytes">
…</template></pre>
        <div v-else class="py-8 text-center text-muted space-y-2">
          <UIcon :name="fileIcon(file.mimeType)" class="size-10" />
          <p class="text-sm">
            {{ t('fileDetail.noPreview') }}
          </p>
        </div>
      </div>

      <UAlert
        v-if="previewFailed" color="warning" variant="subtle" icon="i-lucide-image-off"
        :title="t('fileDetail.previewFailed')" :description="previewFailed.error ?? undefined" data-testid="preview-failed"
        :ui="{ description: 'break-words' }"
      >
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" icon="i-lucide-rotate-ccw" :loading="reprocessing" @click="reprocess">
            {{ t('fileDetail.retryPreview') }}
          </UButton>
        </template>
      </UAlert>
      <p v-else-if="previewPending" class="flex items-center gap-2 text-meta text-muted" data-testid="preview-pending">
        <UIcon name="i-lucide-loader" class="size-4 animate-spin" />
        {{ t('fileDetail.previewPending') }}
      </p>

      <ul v-if="runs.length" class="flex flex-col gap-2" :aria-label="t('fileDetail.runs.label')" data-testid="file-runs">
        <li v-for="run in runs" :key="run.runId ?? `waiting-${run.createdAt}`" class="flex items-start gap-2 text-meta">
          <UIcon :name="runIcon(run).name" class="size-4 shrink-0 mt-0.5" :class="runIcon(run).class" />
          <div class="min-w-0 flex-1">
            <p class="truncate text-default">
              {{ run.workflowName ?? t('fileDetail.runs.starting') }}
            </p>
            <p v-if="run.runId" class="text-muted line-clamp-3">
              {{ t(`automations.runStates.${run.state}`) }}<template v-if="run.errorMessage && !isRunningState(run.state)">
                · <span class="break-words">{{ run.errorMessage }}</span>
              </template>
            </p>
          </div>
          <UButton v-if="run.runId" :to="`/automations/runs/${run.runId}`" size="xs" color="neutral" variant="link" class="px-0 shrink-0" data-testid="file-run-link">
            {{ t('fileDetail.runs.view') }}
          </UButton>
        </li>
      </ul>

      <div class="flex gap-2">
        <UButton
          v-if="activeShares[0]" icon="i-lucide-link" color="neutral" variant="soft" class="flex-1 justify-center"
          @click="copy(activeShares[0].url)"
        >
          {{ t('fileDetail.copyLink') }}
        </UButton>
        <UButton :to="`${file.contentUrl}?download=1`" external icon="i-lucide-download" color="neutral" variant="outline" class="flex-1 justify-center">
          {{ t('fileDetail.download') }}
        </UButton>
      </div>

      <USeparator />

      <dl class="grid grid-cols-[6rem_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm tabular-nums items-baseline">
        <dt class="text-muted">
          {{ t('fileDetail.type') }}
        </dt>
        <dd class="break-all">
          {{ file.mimeType }}
        </dd>
        <dt class="text-muted">
          {{ t('fileDetail.size') }}
        </dt>
        <dd>{{ formatBytes(file.size) }}</dd>
        <template v-if="file.width && file.height">
          <dt class="text-muted">
            {{ t('fileDetail.dimensions') }}
          </dt>
          <dd data-testid="file-dimensions">
            {{ t('fileDetail.dimensionsValue', { width: file.width, height: file.height }) }}
          </dd>
        </template>
        <template v-if="file.takenAt">
          <dt class="text-muted">
            {{ t('fileDetail.taken') }}
          </dt>
          <dd>{{ formatTakenAt(file.takenAt) }}</dd>
        </template>
        <dt class="text-muted">
          {{ t('fileDetail.uploaded') }}
        </dt>
        <dd>{{ formatDate(file.createdAt) }}</dd>
        <dt class="text-muted">
          {{ t('fileDetail.folder') }}
        </dt>
        <dd class="min-w-0">
          <NuxtLink :to="{ path: '/', query: { folder: file.folderId ?? undefined } }" class="inline-flex items-center gap-1 max-w-full hover:text-highlighted" data-testid="file-folder">
            <UIcon :name="file.folderId ? 'i-lucide-folder' : 'i-lucide-files'" class="size-4 shrink-0 text-muted" />
            <span class="truncate">{{ folderPath.length ? folderPath.map(p => p.name).join(' / ') : t('files.title') }}</span>
          </NuxtLink>
        </dd>
        <template v-if="file.originalName !== file.name">
          <dt class="text-muted">
            {{ t('fileDetail.originalName') }}
          </dt>
          <dd class="break-all">
            {{ file.originalName }}
          </dd>
        </template>

      </dl>

      <UFormField :label="t('fileDetail.tags')" :ui="{ label: 'text-muted font-normal' }">
        <UInputMenu
          :key="file.id"
          v-model="tagModel"
          multiple
          create-item
          :items="tagItems"
          :loading="tagBusy"
          :placeholder="t('fileDetail.addTag')"
          :aria-label="t('fileDetail.tags')"
          class="w-full"
          data-testid="file-tags"
          @create="onCreateTag"
        />
      </UFormField>

      <USeparator />

      <FilesFileFields :file="file" />

      <USeparator />

      <FilesFileAttachments :file="file" />

      <USeparator />

      <section class="flex flex-col gap-2">
        <div class="flex items-center justify-between gap-2">
          <h3 class="font-semibold text-highlighted">
            {{ t('fileDetail.shareLinks') }}
          </h3>
          <UButton icon="i-lucide-plus" color="neutral" variant="outline" size="xs" @click="shareOpen = true">
            {{ t('fileDetail.newLink') }}
          </UButton>
        </div>
        <SharingShareDialog v-model:open="shareOpen" :file="file" @created="onShareCreated" />
        <p v-if="visibleShares.length === 0" class="text-sm text-muted">
          {{ t('fileDetail.noLinks') }}
        </p>
        <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="share-list">
          <li v-for="s in visibleShares" :key="s.id" class="p-2 flex items-center gap-2">
            <div class="min-w-0 flex-1">
              <code class="block text-code truncate" :class="{ 'text-muted line-through': !s.active }">{{ s.url }}</code>
              <p class="text-meta text-muted mt-0.5 tabular-nums">
                <template v-if="s.revokedAt">
                  {{ t('fileDetail.revokedOn', { date: formatDate(s.revokedAt) }) }}
                </template>
                <template v-else-if="s.expiresAt">
                  {{ t(s.active ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatDate(s.expiresAt) }) }}
                </template>
                <template v-else>
                  {{ t('fileDetail.expiry.never') }}
                </template>
              </p>
            </div>
            <template v-if="s.active">
              <UButton icon="i-lucide-copy" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.copyLink')" @click="copy(s.url)" />
              <UButton icon="i-lucide-ban" size="xs" color="error" variant="ghost" :aria-label="t('fileDetail.revokeLink')" @click="revoking = s" />
            </template>
          </li>
        </ul>
        <UButton
          v-if="revokedCount" color="neutral" variant="link" size="xs" class="self-start px-0"
          :trailing-icon="showRevoked ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
          :aria-expanded="showRevoked" @click="showRevoked = !showRevoked"
        >
          {{ showRevoked ? t('fileDetail.hideRevoked') : t('fileDetail.showRevoked', { n: revokedCount }) }}
        </UButton>
      </section>
    </div>
    <div v-else class="py-10 grid place-items-center">
      <UIcon name="i-lucide-loader-circle" class="size-6 animate-spin text-muted" />
    </div>

    <template v-if="file">
    <FilesMoveDialog v-model:open="moveOpen" :title="t('move.title')" :description="file.name" :current-id="file.folderId" :busy="moving" @select="moveTo" />

    <UModal v-model:open="deleteOpen" :title="t(retentionDays ? 'fileDetail.trashTitle' : 'fileDetail.deleteTitle')">
      <template #body>
        <div class="text-sm space-y-2">
          <i18n-t v-if="retentionDays" keypath="fileDetail.trashBody" tag="p" :plural="retentionDays">
            <template #name>
              <strong class="break-all">{{ file.name }}</strong>
            </template>
            <template #days>
              {{ retentionDays }}
            </template>
          </i18n-t>
          <i18n-t v-else keypath="fileDetail.deleteBody" tag="p">
            <template #name>
              <strong class="break-all">{{ file.name }}</strong>
            </template>
          </i18n-t>
          <p v-if="activeShares.length">
            {{ t(retentionDays ? 'fileDetail.trashActiveLinks' : 'fileDetail.deleteActiveLinks', activeShares.length) }}
          </p>
        </div>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="deleteOpen = false">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" :loading="deleting" @click="remove">
            {{ retentionDays ? t('fileDetail.moveToTrash') : t('common.delete') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="revokeOpen" :title="t('fileDetail.revokeTitle')">
      <template #body>
        <p class="text-sm">
          {{ t('fileDetail.revokeBody') }}
        </p>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="revoking = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" @click="revoke">
            {{ t('common.revoke') }}
          </UButton>
        </div>
      </template>
    </UModal>
    </template>
  </div>
</template>
