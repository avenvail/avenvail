<script setup lang="ts">
const props = defineProps<{ file: FileDetail }>()

const { t } = useI18n()
const toast = useToast()

const viewing = ref<AttachmentItem | null>(null)
const viewOpen = computed({
  get: () => !!viewing.value,
  set: (v) => { if (!v) viewing.value = null },
})
const content = ref<string | null>(null)
const contentError = ref<string | null>(null)

async function view(attachment: AttachmentItem) {
  viewing.value = attachment
  content.value = null
  contentError.value = null
  try {
    const text = await api<string>(attachment.contentUrl, { responseType: 'text' })
    if (viewing.value?.id !== attachment.id) return
    content.value = attachment.kind === 'json' ? prettyJson(text) : text
  }
  catch (e) {
    contentError.value = problemMessage(e)
  }
}

function prettyJson(text: string) {
  try {
    return JSON.stringify(JSON.parse(text), null, 2)
  }
  catch {
    return text
  }
}

async function copyText() {
  if (content.value === null) return
  try {
    await navigator.clipboard.writeText(content.value)
    toast.add({ title: t('fileDetail.attachments.copied'), color: 'success', icon: 'i-lucide-check' })
  }
  catch {
    toast.add({ title: t('fileDetail.copyError'), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const removing = ref<AttachmentItem | null>(null)
const removeOpen = computed({
  get: () => !!removing.value,
  set: (v) => { if (!v) removing.value = null },
})
const busy = ref(false)

async function remove() {
  const attachment = removing.value
  if (!attachment) return
  busy.value = true
  try {
    await api(`/api/v1/files/${props.file.id}/attachments/${attachment.id}`, { method: 'DELETE' })
    props.file.attachments = props.file.attachments.filter(a => a.id !== attachment.id)
    removing.value = null
    if (viewing.value?.id === attachment.id) viewing.value = null
  }
  catch (e) {
    toast.add({ title: t('fileDetail.attachments.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

const kindIcons: Record<AttachmentKind, string> = {
  text: 'i-lucide-file-text',
  markdown: 'i-lucide-file-type',
  json: 'i-lucide-file-json',
}

function source(attachment: AttachmentItem) {
  const p = attachment.provenance
  if (p.source === 'workflow') return p.workflowName ?? t('fileDetail.fields.deletedWorkflow')
  return p.source === 'api' ? t('fileDetail.attachments.api') : ''
}
</script>

<template>
  <section class="flex flex-col gap-2" data-testid="file-attachments">
    <h3 class="font-semibold text-highlighted">
      {{ t('fileDetail.attachments.title') }}
    </h3>
    <p v-if="file.attachments.length === 0" class="text-sm text-muted">
      {{ t('fileDetail.attachments.none') }}
    </p>
    <ul v-else class="divide-y divide-default border border-default rounded-md">
      <li v-for="a in file.attachments" :key="a.id" class="flex items-center gap-2 p-2">
        <UIcon :name="kindIcons[a.kind]" class="size-4 shrink-0 text-muted" />
        <button type="button" class="min-w-0 flex-1 text-start focus-visible:outline-2 focus-visible:outline-primary rounded" @click="view(a)">
          <span class="block truncate text-sm text-highlighted">{{ a.name }}</span>
          <span class="block truncate text-meta text-muted tabular-nums">
            {{ [formatBytes(a.size), source(a), formatDate(a.createdAt)].filter(Boolean).join(' · ') }}
          </span>
        </button>
        <UButton icon="i-lucide-download" size="xs" color="neutral" variant="ghost" :to="`${a.contentUrl}?download=1`" external :aria-label="t('fileDetail.attachments.download', { name: a.name })" />
        <UButton icon="i-lucide-trash-2" size="xs" color="error" variant="ghost" :aria-label="t('fileDetail.attachments.delete', { name: a.name })" @click="removing = a" />
      </li>
    </ul>

    <UModal v-model:open="viewOpen" :title="viewing?.name ?? ''" :description="viewing ? t(`fileDetail.attachments.kinds.${viewing.kind}`) : undefined" :ui="{ content: 'sm:max-w-2xl' }">
      <template #body>
        <UAlert v-if="contentError" color="error" variant="subtle" :title="contentError" />
        <pre v-else-if="content !== null" class="max-h-[60vh] overflow-auto text-code whitespace-pre-wrap break-words" data-testid="attachment-content">{{ content }}</pre>
        <div v-else class="py-6 grid place-items-center">
          <UIcon name="i-lucide-loader-circle" class="size-6 animate-spin text-muted" />
        </div>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton v-if="viewing" color="neutral" variant="ghost" icon="i-lucide-download" :to="`${viewing.contentUrl}?download=1`" external>
            {{ t('fileDetail.download') }}
          </UButton>
          <UButton color="neutral" variant="outline" icon="i-lucide-copy" :disabled="content === null" @click="copyText">
            {{ t('fileDetail.attachments.copy') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="removeOpen" :title="removing ? t('fileDetail.attachments.deleteTitle', { name: removing.name }) : ''">
      <template #body>
        <p class="text-sm text-muted">
          {{ t('fileDetail.attachments.deleteHelp') }}
        </p>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="removing = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" :loading="busy" @click="remove">
            {{ t('common.delete') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
