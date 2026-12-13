<template>
	<div class="flex flex-1 min-h-0 flex-col gap-3" data-testid="transcript-tab">
		<template v-if="transcript">
			<div v-if="active" class="shrink-0 space-y-1.5" data-testid="transcription-active">
				<div class="flex items-center gap-2 text-meta text-muted">
					<UIcon name="i-lucide-loader-circle" class="size-4 shrink-0 animate-spin motion-reduce:animate-none" />
					<span class="flex-1 tabular-nums">{{ activeLabel }}</span>
					<UButton v-if="canCancel" size="xs" color="neutral" variant="ghost" :loading="cancelling" data-testid="transcription-cancel" @click="emit('cancel')">
						{{ t('common.cancel') }}
					</UButton>
				</div>
				<UProgress v-if="progress !== null" :model-value="progress" size="xs" />
			</div>
			<p v-else-if="failure" class="flex shrink-0 items-start gap-2 text-meta text-error" data-testid="transcription-failed">
				<UIcon name="i-lucide-circle-alert" class="size-4 shrink-0 mt-0.5" />
				<span class="flex-1 break-words">{{ failure }}</span>
				<UButton v-if="transcribable" size="xs" color="neutral" variant="outline" data-testid="transcription-retry" @click="openFor([fileId])">
					{{ t('transcription.status.retry') }}
				</UButton>
			</p>
			<TranscriptionTranscript
				:key="fileId"
				:file-id="fileId"
				:transcript="transcript"
				:media="media"
				:visible="visible"
				:can-retranscribe="transcribable && !active"
				:segments-url="segmentsUrl"
				@changed="emit('changed', $event)"
			/>
		</template>

		<div v-else-if="active" class="flex flex-col items-center gap-2 py-8 text-center" data-testid="transcription-active">
			<UIcon name="i-lucide-loader-circle" class="size-6 text-muted animate-spin motion-reduce:animate-none" />
			<p class="text-sm font-medium text-highlighted tabular-nums">
				{{ activeLabel }}
			</p>
			<UProgress v-if="progress !== null" :model-value="progress" size="xs" class="w-40" />
			<UButton v-if="canCancel" size="xs" color="neutral" variant="ghost" :loading="cancelling" data-testid="transcription-cancel" @click="emit('cancel')">
				{{ t('common.cancel') }}
			</UButton>
		</div>

		<div v-else-if="hasTranscript && loadError && !loading" class="flex flex-col items-center gap-1 px-4 py-8 text-center" data-testid="transcript-load-error">
			<UIcon name="i-lucide-circle-alert" class="mb-1 size-6 text-error" />
			<p class="text-sm font-medium text-highlighted">
				{{ t('transcription.transcript.loadError') }}
			</p>
			<p class="max-w-60 text-sm text-muted break-words">
				{{ loadError }}
			</p>
			<UButton size="sm" color="neutral" variant="outline" icon="i-lucide-rotate-cw" class="mt-3" data-testid="transcript-load-retry" @click="emit('retry')">
				{{ t('transcription.status.retry') }}
			</UButton>
		</div>

		<div v-else-if="hasTranscript" class="grid place-items-center py-8" data-testid="transcript-loading">
			<UIcon name="i-lucide-loader-circle" class="size-5 text-muted animate-spin motion-reduce:animate-none" />
		</div>

		<div v-else class="flex flex-col items-center gap-1 px-4 py-8 text-center" data-testid="transcript-empty">
			<UIcon name="i-lucide-audio-lines" class="mb-1 size-6 text-dimmed" />
			<p class="text-sm font-medium text-highlighted">
				{{ t('transcription.empty.title') }}
			</p>
			<p class="max-w-60 text-sm text-muted">
				{{ t('transcription.empty.description') }}
			</p>
			<p v-if="failure" class="mt-2 flex items-start gap-1.5 text-start text-meta text-error" data-testid="transcription-failed">
				<UIcon name="i-lucide-circle-alert" class="size-4 shrink-0 mt-0.5" />
				<span class="break-words">{{ failure }}</span>
			</p>
			<p v-for="r in skipped" :key="r.processor" class="mt-2 text-meta text-muted" data-testid="processing-skipped">
				{{ t(`fileDetail.skipped.${r.skipReason}`, { name: r.name }) }}
			</p>
			<UButton
				v-if="transcribable"
				size="sm"
				color="neutral"
				variant="outline"
				class="mt-3"
				data-testid="transcription-transcribe"
				@click="openFor([fileId])"
			>
				{{ failure ? t('transcription.status.retry') : t('transcription.status.transcribe') }}
			</UButton>
		</div>
	</div>
</template>

<script setup lang="ts">
import type { FileTranscriptionStatus, ProcessingItem, TranscriptItem } from '~/api/generated'

const props = withDefaults(defineProps<{
	fileId: string
	transcribable: boolean
	hasTranscript: boolean
	transcript: TranscriptItem | null
	status: FileTranscriptionStatus | null
	cancelling?: boolean
	media?: HTMLMediaElement | null
	visible?: boolean
	segmentsUrl?: string | null
	/** Skipped automatic transcriptions, explained in the empty state. */
	skipped?: ProcessingItem[]
	loading?: boolean
	loadError?: string | null
}>(), { cancelling: false, media: null, visible: true, segmentsUrl: null, skipped: () => [], loading: false, loadError: null })
const emit = defineEmits<{ changed: [transcript: TranscriptItem | null], cancel: [], retry: [] }>()

const { t } = useI18n()
const { openFor } = useTranscribeDialog()

const active = computed(() => props.status?.active ?? null)
const canCancel = computed(() => !!active.value && (!!active.value.consumerId || active.value.canCancel))
const progress = computed(() => active.value?.progress != null ? Math.round(active.value.progress * 100) : null)
const activeLabel = computed(() => {
	const a = active.value
	if (!a) return ''
	if (a.state === 'queued') return t('transcription.status.queued')
	return progress.value !== null ? t('transcription.status.progress', { percent: progress.value }) : t('transcription.status.transcribing')
})
const failure = computed(() => {
	const failed = props.status?.failed
	if (!failed || active.value) return null
	return t('transcription.status.failed', { reason: failed.error ?? t('errors.generic') })
})
</script>
