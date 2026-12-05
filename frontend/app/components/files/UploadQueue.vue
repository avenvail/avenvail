<template>
	<section
		v-if="total > 0"
		class="absolute z-40 bottom-4 end-4 w-[min(24rem,calc(100%-2rem))] rounded-lg border border-default bg-default shadow-lg overflow-hidden"
		:aria-label="t('files.uploadsLabel')"
	>
		<div class="flex items-center gap-2 ps-4 pe-2 py-2 bg-muted border-b border-default">
			<p class="flex-1 min-w-0 truncate font-medium text-highlighted tabular-nums" role="status" aria-live="polite">
				{{ summary }}
			</p>
			<UButton
				v-if="counts.failed > 1"
				size="xs" color="neutral" variant="ghost" icon="i-lucide-refresh-cw"
				@click="uploads.retryFailed()"
			>
				{{ t('uploads.retryAll') }}
			</UButton>
			<UButton
				size="xs" color="neutral" variant="ghost"
				:icon="expanded ? 'i-lucide-chevron-down' : 'i-lucide-chevron-up'"
				:aria-label="expanded ? t('uploads.collapse') : t('uploads.expand')"
				:aria-expanded="expanded"
				@click="expanded = !expanded"
			/>
			<UButton
				v-if="uploads.active.value === 0"
				size="xs" color="neutral" variant="ghost" icon="i-lucide-x"
				:aria-label="t('uploads.close')"
				@click="uploads.clearFinished()"
			/>
		</div>
		<UProgress v-if="uploads.active.value > 0 && uploads.progress.value !== null" :model-value="Math.round(uploads.progress.value * 100)" size="2xs" :ui="{ base: 'rounded-none' }" />

		<ul v-show="expanded" class="max-h-72 overflow-y-auto divide-y divide-default" data-testid="upload-queue">
			<li v-for="job in jobs" :key="job.id" class="flex items-center gap-3 ps-4 pe-2 py-2">
				<UIcon :name="uploadStatus[job.status].icon" class="size-4 shrink-0" :class="statusText[uploadStatus[job.status].color]" />
				<div class="min-w-0 flex-1">
					<p class="truncate text-default" :title="job.name">
						{{ job.name }}
					</p>
					<UProgress v-if="job.status === 'uploading'" :model-value="Math.round(job.progress * 100)" size="xs" class="my-1" :aria-label="t('files.uploading', { name: job.name })" />
					<p class="text-meta tabular-nums" :class="job.status === 'failed' ? 'text-error line-clamp-2' : 'text-muted truncate'" :title="job.status === 'failed' ? job.error ?? '' : undefined">
						{{ formatBytes(job.size) }} · {{ statusLine(job) }}
					</p>
					<p v-if="job.copies && job.status !== 'failed'" class="flex items-center gap-1 min-w-0 text-meta text-muted" data-testid="upload-copies">
						<UIcon name="i-lucide-copy" class="size-3.5 shrink-0" />
						<i18n-t keypath="uploads.alreadyInLibrary" tag="span" class="truncate" :plural="job.copies.count">
							<template #name>
								<NuxtLink :to="fileLocation(job.copies.files[0]!)" class="text-default hover:text-highlighted underline-offset-2 hover:underline">{{ job.copies.files[0]!.name }}</NuxtLink>
							</template>
							<template #n>
								{{ job.copies.count - 1 }}
							</template>
						</i18n-t>
					</p>
				</div>
				<div class="flex items-center gap-1 shrink-0">
					<template v-if="job.status === 'queued' || job.status === 'uploading'">
						<UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" :aria-label="t('uploads.cancel', { name: job.name })" @click="uploads.cancel(job.id)" />
					</template>
					<template v-else-if="job.status === 'failed'">
						<UButton size="xs" color="neutral" variant="outline" icon="i-lucide-refresh-cw" @click="uploads.retry(job.id)">
							{{ t('common.retry') }}
						</UButton>
						<UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" :aria-label="t('common.dismiss')" @click="uploads.dismiss(job.id)" />
					</template>
					<template v-else-if="job.status === 'processing'">
						<UButton v-if="job.shareUrl" size="xs" color="neutral" variant="ghost" icon="i-lucide-copy" :aria-label="t('fileDetail.copyLink')" @click="copy(job.shareUrl)" />
					</template>
					<template v-else-if="job.status === 'done' && job.fileId">
						<UButton v-if="job.shareUrl" size="xs" color="neutral" variant="ghost" icon="i-lucide-copy" :aria-label="t('fileDetail.copyLink')" @click="copy(job.shareUrl)" />
						<UButton size="xs" color="neutral" variant="outline" @click="emit('open', job.fileId)">
							{{ t('uploads.open') }}
						</UButton>
					</template>
					<template v-else>
						<UButton size="xs" color="neutral" variant="ghost" icon="i-lucide-x" :aria-label="t('common.dismiss')" @click="uploads.dismiss(job.id)" />
					</template>
				</div>
			</li>
		</ul>
	</section>
</template>

<script setup lang="ts">
const props = defineProps<{ uploads: ReturnType<typeof useUploads> }>()
const emit = defineEmits<{ open: [fileId: string] }>()

const { t } = useI18n()
const expanded = ref(true)

const jobs = computed(() => props.uploads.jobs.value)
const counts = computed(() => props.uploads.counts.value)
const total = computed(() => jobs.value.length)

const summary = computed(() => {
	if (props.uploads.active.value > 0) return t('uploads.progress', { done: counts.value.done, total: total.value })
	if (counts.value.failed > 0 && counts.value.done > 0) return t('uploads.mixedSummary', { done: counts.value.done, failed: counts.value.failed })
	if (counts.value.failed > 0) return t('uploads.failedSummary', counts.value.failed)
	return t('uploads.complete', counts.value.done)
})

watch(() => props.uploads.active.value, (now, before) => {
	if (now > before) expanded.value = true
})

function statusLine(job: UploadJob) {
	if (job.status === 'uploading' && job.phase === 'reconnecting') return t('uploads.reconnecting')
	if (job.status === 'uploading' && job.phase === 'finishing') return t('uploads.finishing')
	if (job.status === 'uploading') return t('uploads.percent', { value: Math.round(job.progress * 100) })
	if (job.status === 'failed') return job.error ?? t('uploads.status.failed')
	return t(`uploads.status.${job.status}`)
}

const copy = useCopyLink()
</script>
