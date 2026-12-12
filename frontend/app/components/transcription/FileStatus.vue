<template>
	<div v-if="status?.active || status?.failed || canTranscribe" class="space-y-1.5" data-testid="transcription-status">
		<div v-if="status?.active" class="flex items-center gap-2 text-meta text-muted" data-testid="transcription-active">
			<UIcon name="i-lucide-audio-lines" class="size-4 shrink-0" />
			<span class="flex-1 tabular-nums">{{ activeLabel }}</span>
			<UButton
				v-if="status.active.consumerId || status.active.canCancel"
				size="xs"
				color="neutral"
				variant="ghost"
				:loading="cancelling"
				data-testid="transcription-cancel"
				@click="cancel"
			>
				{{ t('common.cancel') }}
			</UButton>
		</div>
		<UProgress v-if="status?.active" :model-value="status.active.progress != null ? Math.round(status.active.progress * 100) : null" size="xs" />
		<p v-else-if="status?.failed" class="flex items-start gap-2 text-meta text-error" data-testid="transcription-failed">
			<UIcon name="i-lucide-circle-alert" class="size-4 shrink-0 mt-0.5" />
			<span class="flex-1 break-words">{{ t('transcription.status.failed', { reason: status.failed.error ?? t('errors.generic') }) }}</span>
		</p>
		<UButton
			v-if="canTranscribe && !status?.active"
			size="xs"
			color="neutral"
			variant="outline"
			icon="i-lucide-audio-lines"
			data-testid="transcription-transcribe"
			@click="openFor([fileId])"
		>
			{{ hasTranscript ? t('transcription.status.retranscribe') : t('transcription.status.transcribe') }}
		</UButton>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'
import type { FileTranscriptionStatus } from '~/api/generated'

const props = defineProps<{
	fileId: string
	mimeType: string
	hasTranscript?: boolean
}>()

const { t } = useI18n()
const showError = useErrorToast()
const { openFor } = useTranscribeDialog()
const live = useLiveEvents()
const status = ref<FileTranscriptionStatus | null>(null)
const cancelling = ref(false)

const canTranscribe = computed(() => isTranscribable(props.mimeType))
const activeLabel = computed(() => {
	const active = status.value?.active
	if (!active) return ''
	if (active.state === 'queued') return t('transcription.status.queued')
	return active.progress != null
		? t('transcription.status.progress', { percent: Math.round(active.progress * 100) })
		: t('transcription.status.transcribing')
})

async function load() {
	if (!canTranscribe.value) {
		status.value = null
		return
	}
	try {
		status.value = (await Api.getFileTranscription({ path: { fileId: props.fileId } })).data
	}
	catch {
		status.value = null
	}
}

watch(() => props.fileId, load, { immediate: true })
live.on('files.changed', (change) => {
	if (!change.fileIds || change.fileIds.includes(props.fileId)) void load()
})
live.onResync(() => { void load() })

async function cancel() {
	const active = status.value?.active
	if (!active) return
	cancelling.value = true
	try {
		if (active.consumerId) await Api.withdrawFileTranscription({ path: { fileId: props.fileId, consumerId: active.consumerId } })
		else await Api.cancelTranscriptionJob({ path: { jobId: active.jobId } })
		await load()
	}
	catch (e) {
		showError(t('transcription.status.cancelError'), e)
	}
	finally {
		cancelling.value = false
	}
}

defineExpose({ reload: load })
</script>
