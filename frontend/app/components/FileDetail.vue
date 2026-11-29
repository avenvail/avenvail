<script setup lang="ts">
const props = defineProps<{ id: string }>()
const emit = defineEmits<{ changed: [file: FileDetail], moved: [file: FileDetail], deleted: [file: FileDetail, trashed: boolean] }>()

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
    await loadText()
  }
  catch (e) {
    file.value = null
    loadError.value = problemMessage(e)
  }
}

async function loadText() {
  textPreview.value = null
  const f = file.value
  if (!f || !f.mimeType.startsWith('text/plain')) return
  const response = await fetch(f.contentUrl, { headers: { Range: `bytes=0-${previewBytes - 1}` }, credentials: 'same-origin' })
  if (response.ok) textPreview.value = await response.text()
}

watch(() => props.id, load, { immediate: true })

const kind = computed(() => {
  const type = file.value?.mimeType ?? ''
  if (/^image\/(png|jpeg|gif|webp|avif)$/.test(type)) return 'image'
  if (/^video\/(mp4|webm)$/.test(type)) return 'video'
  if (/^audio\//.test(type)) return 'audio'
  if (type.startsWith('text/plain')) return 'text'
  return 'none'
})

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

const renaming = ref(false)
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

function shareState(s: Share): LinkState {
  if (s.revokedAt) return 'revoked'
  return s.active ? 'active' : 'expired'
}
</script>

<template>
  <UAlert v-if="loadError" color="error" variant="subtle" :title="t('fileDetail.loadError')" :description="loadError" />
  <div v-else-if="file" class="space-y-6" data-testid="file-detail">
    <div class="rounded-lg border border-default bg-elevated overflow-hidden grid place-items-center min-h-40">
      <img v-if="kind === 'image'" :src="file.contentUrl" :alt="file.name" class="max-h-[50vh] w-full object-contain">
      <video v-else-if="kind === 'video'" :src="file.contentUrl" controls preload="metadata" class="max-h-[50vh] w-full" />
      <audio v-else-if="kind === 'audio'" :src="file.contentUrl" controls preload="metadata" class="w-full p-4" />
      <pre v-else-if="kind === 'text' && textPreview !== null" class="w-full max-h-[50vh] overflow-auto p-3 text-code whitespace-pre-wrap break-all">{{ textPreview }}<template v-if="file.size > previewBytes">
…</template></pre>
      <div v-else class="py-10 text-center text-muted space-y-2">
        <UIcon name="i-lucide-file" class="size-10" />
        <p>{{ t('fileDetail.noPreview') }}</p>
      </div>
    </div>

    <section class="space-y-2">
      <form v-if="renaming" class="flex gap-2" @submit.prevent="rename">
        <UInput v-model="newName" :aria-label="t('fileDetail.fileName')" required maxlength="255" class="flex-1" autofocus @keydown.esc="renaming = false" />
        <UButton type="submit" :loading="saving">
          {{ t('common.save') }}
        </UButton>
        <UButton color="neutral" variant="ghost" @click="renaming = false">
          {{ t('common.cancel') }}
        </UButton>
      </form>
      <div v-else class="flex items-start gap-2">
        <h3 class="text-subsection text-highlighted break-all flex-1" data-testid="file-name">
          {{ file.name }}
        </h3>
        <UButton icon="i-lucide-pencil" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.rename')" @click="startRename" />
      </div>
      <UAlert v-if="renameError" color="error" variant="subtle" :title="renameError" icon="i-lucide-circle-alert">
        <template v-if="conflict" #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="reloadAfterConflict">
            {{ t('common.reload') }}
          </UButton>
        </template>
      </UAlert>

      <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 tabular-nums">
        <dt class="text-muted">
          {{ t('fileDetail.type') }}
        </dt>
        <dd>{{ file.mimeType }}</dd>
        <dt class="text-muted">
          {{ t('fileDetail.size') }}
        </dt>
        <dd>{{ formatBytes(file.size) }}</dd>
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

      <div class="flex flex-wrap gap-2 pt-1">
        <UButton :to="`${file.contentUrl}?download=1`" external icon="i-lucide-download" color="neutral" variant="outline" size="sm">
          {{ t('fileDetail.download') }}
        </UButton>
        <UButton
          v-if="activeShares[0]" icon="i-lucide-link" color="neutral" variant="outline" size="sm"
          @click="copy(activeShares[0].url)"
        >
          {{ t('fileDetail.copyLink') }}
        </UButton>
        <UButton icon="i-lucide-folder-input" color="neutral" variant="outline" size="sm" @click="moveOpen = true">
          {{ t('move.action') }}
        </UButton>
        <UButton icon="i-lucide-trash-2" color="error" variant="ghost" size="sm" class="ms-auto" @click="deleteOpen = true">
          {{ t('common.delete') }}
        </UButton>
      </div>
    </section>

    <section class="space-y-3">
      <div>
        <h4 class="text-subsection text-highlighted">
          {{ t('fileDetail.shareLinks') }}
        </h4>
        <p class="text-meta text-muted">
          {{ t('fileDetail.shareLinksHelp') }}
        </p>
      </div>
      <UButton icon="i-lucide-plus" color="neutral" variant="outline" @click="shareOpen = true">
        {{ t('fileDetail.newLink') }}
      </UButton>
      <SharingShareDialog v-model:open="shareOpen" :file="file" @created="onShareCreated" />
      <p v-if="shares.length === 0" class="text-sm text-muted">
        {{ t('fileDetail.noLinks') }}
      </p>
      <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="share-list">
        <li v-for="s in shares" :key="s.id" class="p-2 flex items-center gap-2">
          <div class="min-w-0 flex-1">
            <div class="flex items-center gap-2">
              <UBadge size="sm" variant="subtle" :color="linkStatus[shareState(s)].color" :icon="linkStatus[shareState(s)].icon">
                {{ t(`common.status.${shareState(s)}`) }}
              </UBadge>
              <code class="text-code truncate" :class="{ 'text-muted line-through': !s.active }">{{ s.url }}</code>
            </div>
            <p class="text-meta text-muted mt-1 tabular-nums">
              {{ t('fileDetail.created', { date: formatDate(s.createdAt) }) }}
              <template v-if="s.revokedAt">
                · {{ t('fileDetail.revokedOn', { date: formatDate(s.revokedAt) }) }}
              </template>
              <template v-else-if="s.expiresAt">
                · {{ t(s.active ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatDate(s.expiresAt) }) }}
              </template>
            </p>
          </div>
          <template v-if="s.active">
            <UButton icon="i-lucide-copy" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.copyLink')" @click="copy(s.url)" />
            <UButton icon="i-lucide-ban" size="xs" color="error" variant="ghost" :aria-label="t('fileDetail.revokeLink')" @click="revoking = s" />
          </template>
        </li>
      </ul>
    </section>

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
  </div>
  <div v-else class="py-10 grid place-items-center">
    <UIcon name="i-lucide-loader-circle" class="size-6 animate-spin text-muted" />
  </div>
</template>
