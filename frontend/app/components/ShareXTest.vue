<script setup lang="ts">
const props = defineProps<{ token: string }>()
const { t } = useI18n()
const toast = useToast()

const sending = ref(false)
const result = ref<UploadResponse | null>(null)
const error = ref<string | null>(null)
const deleting = ref(false)
const deleted = ref(false)

async function send() {
  sending.value = true
  error.value = null
  result.value = null
  deleted.value = false
  try {
    result.value = await testUpload(props.token, t('sharexTest.imageLabel'))
  }
  catch (e) {
    error.value = problemMessage(e)
  }
  finally {
    sending.value = false
  }
}

async function remove() {
  if (!result.value) return
  deleting.value = true
  try {
    await api(`/api/v1/files/${result.value.id}`, { method: 'DELETE' })
    await api(`/api/v1/trash/${result.value.id}`, { method: 'DELETE' }).catch(() => {})
    deleted.value = true
  }
  catch (e) {
    toast.add({ title: t('sharexTest.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    deleting.value = false
  }
}
</script>

<template>
  <div class="space-y-3">
    <div class="flex flex-wrap items-center gap-2">
      <UButton icon="i-lucide-send" color="neutral" variant="outline" :loading="sending" @click="send">
        {{ result ? t('sharexTest.again') : t('sharexTest.send') }}
      </UButton>
      <span class="text-xs text-muted">{{ t('sharexTest.hint') }}</span>
    </div>

    <UAlert
      v-if="error" color="error" variant="subtle" icon="i-lucide-circle-alert"
      :title="t('sharexTest.failed')" :description="t('sharexTest.failedDetail', { detail: error })"
    />

    <div v-if="result" class="flex flex-wrap gap-3 rounded-md border border-default p-3">
      <img v-if="result.thumbnailUrl && !deleted" :src="result.thumbnailUrl" :alt="t('sharexTest.thumbnailAlt')" class="size-16 shrink-0 rounded object-cover bg-elevated">
      <dl class="min-w-0 flex-1 basis-56 grid grid-cols-[max-content_1fr] gap-x-3 gap-y-1 text-xs">
        <dt class="text-muted">
          {{ t('sharexTest.url') }}
        </dt>
        <dd class="truncate">
          <a :href="result.shareUrl ?? result.url" target="_blank" rel="noopener" class="text-primary underline">{{ result.shareUrl ?? result.url }}</a>
        </dd>
        <template v-if="result.thumbnailUrl">
          <dt class="text-muted">
            {{ t('sharexTest.thumbnail') }}
          </dt>
          <dd class="truncate">
            {{ result.thumbnailUrl }}
          </dd>
        </template>
        <dt class="text-muted">
          {{ t('sharexTest.deletion') }}
        </dt>
        <dd class="truncate">
          <a :href="result.deletionUrl" target="_blank" rel="noopener" class="text-primary underline">{{ result.deletionUrl }}</a>
        </dd>
      </dl>
      <div class="shrink-0 self-center">
        <UBadge v-if="deleted" color="neutral" variant="subtle">
          {{ t('sharexTest.deleted') }}
        </UBadge>
        <UButton v-else size="sm" color="error" variant="ghost" icon="i-lucide-trash-2" :loading="deleting" @click="remove">
          {{ t('sharexTest.delete') }}
        </UButton>
      </div>
    </div>
  </div>
</template>
