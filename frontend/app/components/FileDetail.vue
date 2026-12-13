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
					<AppIconButton icon="i-lucide-ellipsis" size="sm" :label="t('fileDetail.actions')" />
				</UDropdownMenu>
			</template>
			<AppIconButton v-if="closable" icon="i-lucide-x" size="sm" :label="t('files.closeDetails')" @click="emit('close')" />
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
					v-if="(kind === 'image' && !previewFailed) || (kind === 'pdf' && file.thumbnailUrl && !thumbnailBroken)" type="button" class="group relative w-full cursor-zoom-in focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
					:aria-label="t('fileDetail.openPreview')" @click="emit('preview')"
				>
					<img :src="file.thumbnailUrl ?? file.contentUrl" :alt="file.name" class="max-h-[280px] w-full object-contain" @error="thumbnailBroken = kind === 'pdf'">
					<span class="absolute top-2 end-2 grid place-items-center size-7 rounded-md bg-default/90 text-default shadow-sm ring ring-default pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-visible:opacity-100 transition-opacity">
						<UIcon name="i-lucide-maximize-2" class="size-4" />
					</span>
				</button>
				<video v-else-if="kind === 'video'" ref="mediaElement" :src="file.contentUrl" :poster="file.thumbnailUrl ?? undefined" controls preload="metadata" class="max-h-[280px] w-full">
					<track v-if="captions" kind="captions" :src="captions.src" :srclang="captions.srclang" :label="t('transcription.transcript.captions')" default>
				</video>
				<div v-else-if="kind === 'audio'" class="w-full p-4 space-y-3">
					<img v-if="file.thumbnailUrl && !thumbnailBroken" :src="file.thumbnailUrl" alt="" class="mx-auto max-h-40 rounded-md" data-testid="audio-cover" @error="thumbnailBroken = true">
					<audio ref="mediaElement" :src="file.contentUrl" controls preload="metadata" class="w-full">
						<track v-if="captions" kind="captions" :src="captions.src" :srclang="captions.srclang" :label="t('transcription.transcript.captions')" default>
					</audio>
				</div>
				<pre v-else-if="kind === 'text' && textPreview !== null" class="w-full max-h-[280px] overflow-auto p-3 text-code whitespace-pre-wrap break-all">{{ textPreview }}<template v-if="file.size > previewBytes">
…</template></pre>
				<button
					v-else-if="kind === 'document' && textPreview !== null" type="button"
					class="group relative w-full text-start cursor-zoom-in focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
					:aria-label="t('fileDetail.openPreview')" data-testid="document-text-preview" @click="emit('preview')"
				>
					<span class="block max-h-[280px] overflow-hidden p-3 text-sm whitespace-pre-wrap break-words mask-b-from-80%">{{ textPreview }}</span>
					<span class="absolute top-2 end-2 grid place-items-center size-7 rounded-md bg-default/90 text-default shadow-sm ring ring-default pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-visible:opacity-100 transition-opacity">
						<UIcon name="i-lucide-maximize-2" class="size-4" />
					</span>
				</button>
				<div v-else-if="kind === 'pdf' || (kind === 'document' && isWordDocument(file.mimeType))" class="py-8 flex flex-col items-center gap-3 text-muted">
					<UIcon :name="fileIcon(file.mimeType)" class="size-10" />
					<UButton size="sm" color="neutral" variant="outline" icon="i-lucide-eye" :label="t('preview.open')" @click="emit('preview')" />
				</div>
				<div v-else class="py-8 text-center text-muted space-y-2">
					<UIcon :name="fileIcon(file.mimeType)" class="size-10" />
					<p class="text-sm">
						{{ t('fileDetail.noPreview') }}
					</p>
				</div>
			</div>

			<UAlert
				v-if="previewFailed" color="warning" variant="subtle" :icon="failedKind === 'text' ? 'i-lucide-file-x' : 'i-lucide-image-off'"
				:title="t(failedKind === 'text' ? 'fileDetail.textFailed' : 'fileDetail.previewFailed')" :description="failedDescription" data-testid="preview-failed"
				:ui="{ description: 'break-words' }"
			>
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" icon="i-lucide-rotate-cw" :loading="reprocessing" @click="reprocess()">
						{{ t('fileDetail.retryPreview') }}
					</UButton>
				</template>
			</UAlert>
			<p v-else-if="previewPending" class="flex items-center gap-2 text-meta text-muted" data-testid="preview-pending">
				<UIcon name="i-lucide-loader-circle" class="size-4 animate-spin" />
				{{ t(pendingKind === 'text' ? 'fileDetail.textPending' : 'fileDetail.previewPending') }}
			</p>

			<p v-for="r in skipped" :key="r.processor" class="flex items-center gap-2 text-meta text-muted" data-testid="processing-skipped">
				<UIcon name="i-lucide-circle-slash" class="size-4 shrink-0" />
				<span class="flex-1">{{ t(`fileDetail.skipped.${r.skipReason}`, { name: r.name }) }}</span>
				<UButton v-if="runnable(r)" size="xs" color="neutral" variant="ghost" :loading="reprocessing" @click="reprocess(r.processor)">
					{{ t('fileDetail.runNow') }}
				</UButton>
			</p>

			<TranscriptionFileStatus :file-id="file.id" :mime-type="file.mimeType" :has-transcript="hasTranscript" />

			<TranscriptionTranscript v-if="transcript" :key="file.id" :file-id="file.id" :transcript="transcript" :media="mediaElement" @changed="loadTranscript" />

			<p v-if="file.createdBy" class="flex items-start gap-2 text-meta text-muted" data-testid="file-created-by">
				<UIcon name="i-lucide-workflow" class="size-4 shrink-0 mt-0.5" />
				<i18n-t :keypath="file.createdBy.sourceFileId ? 'fileDetail.createdBy.fromFile' : 'fileDetail.createdBy.workflow'" tag="span" class="flex-1 min-w-0 break-words">
					<template #workflow>
						<NuxtLink v-if="file.createdBy.workflowName" :to="`/automations/${file.createdBy.workflowId}`" class="text-default hover:underline">{{ file.createdBy.workflowName }}</NuxtLink>
						<span v-else>{{ t('fileDetail.createdBy.deletedWorkflow') }}</span>
					</template>
					<template #file>
						<NuxtLink :to="{ path: '/', query: { file: file.createdBy.sourceFileId } }" class="text-default hover:underline">{{ file.createdBy.sourceFileName }}</NuxtLink>
					</template>
				</i18n-t>
				<UButton v-if="file.createdBy.runId" :to="`/automations/runs/${file.createdBy.runId}`" size="xs" color="neutral" variant="link" class="px-0 shrink-0" data-testid="file-created-by-run">
					{{ t('fileDetail.runs.view') }}
				</UButton>
			</p>

			<FilesFileRuns v-if="runs.length" :runs="runs" />

			<FilesFileCopies v-if="file.copies" :copies="file.copies" />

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
				<template v-if="mediaDuration">
					<dt class="text-muted">
						{{ t('fileDetail.duration') }}
					</dt>
					<dd data-testid="file-duration">
						{{ mediaDuration }}
					</dd>
				</template>
				<template v-if="file.media?.frameRate">
					<dt class="text-muted">
						{{ t('fileDetail.frameRate') }}
					</dt>
					<dd>{{ t('fileDetail.frameRateValue', { rate: n(file.media.frameRate, { maximumFractionDigits: 2 }) }) }}</dd>
				</template>
				<template v-if="codecs">
					<dt class="text-muted">
						{{ t('fileDetail.codecs') }}
					</dt>
					<dd data-testid="file-codecs">
						{{ codecs }}
					</dd>
				</template>
				<template v-if="file.media?.bitrate">
					<dt class="text-muted">
						{{ t('fileDetail.bitrate') }}
					</dt>
					<dd>{{ formatBitrate(file.media.bitrate, locale) }}</dd>
				</template>
				<template v-if="file.takenAt">
					<dt class="text-muted">
						{{ t(file.media ? 'fileDetail.recorded' : 'fileDetail.taken') }}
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

			<USeparator />

			<FilesFileShares :file="file" @created="onShareCreated" @changed="emit('changed', file)" />

			<USeparator />

			<section class="flex flex-col gap-2">
				<h3 class="font-semibold text-highlighted">
					{{ t('fileDetail.tags') }}
				</h3>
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
			</section>

			<USeparator />

			<FilesFileFields :file="file" />

			<USeparator />

			<FilesFileAttachments :file="file" />
		</div>
		<div v-else class="py-10 grid place-items-center">
			<UIcon name="i-lucide-loader-circle" class="size-6 animate-spin text-muted" />
		</div>

		<template v-if="file">
			<FilesMoveDialog v-model:open="moveOpen" :title="t('move.title')" :description="file.name" :current-id="file.folderId" :busy="moving" @select="moveTo" />

			<AppConfirmDialog
				v-model:open="deleteOpen"
				:title="t(retentionDays ? 'fileDetail.trashTitle' : 'fileDetail.deleteTitle')"
				:confirm-label="retentionDays ? t('fileDetail.moveToTrash') : t('common.delete')"
				:busy="deleting"
				@confirm="remove"
			>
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
			</AppConfirmDialog>
		</template>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ id: string, closable?: boolean, automation?: FileAutomationStatus | null }>()
const emit = defineEmits<{ changed: [file: FileDetail], moved: [file: FileDetail], deleted: [file: FileDetail, trashed: boolean], close: [], preview: [] }>()

const { t, n, locale } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const renaming = ref(false)
const { file, loadError, textPreview, previewBytes, previewFailed, previewPending, failedKind, pendingKind, runs, load } = useFileDetail({
	id: () => props.id,
	automation: () => props.automation,
	paused: () => renaming.value,
	onChanged: fresh => emit('changed', fresh),
})
const reprocessing = ref(false)
const failedDescription = computed(() => {
	const failed = previewFailed.value
	if (!failed) return undefined
	const hint = failed.errorKind ? t(`fileDetail.errorKind.${failed.errorKind}`) : null
	return [failed.error, hint].filter(Boolean).join(' ') || undefined
})
const mediaDuration = computed(() => formatMediaDuration(file.value?.media?.durationMs))
const codecs = computed(() => {
	const media = file.value?.media
	if (!media) return null
	const parts = [media.videoCodec, media.audioCodec].filter((c): c is string => !!c).map(codecName)
	if (media.videoCodec && media.hasAudio === false) parts.push(t('fileDetail.noAudio'))
	return parts.length ? parts.join(' · ') : null
})
const transcriptionProcessor = 'avenvail.transcription.transcribe'
const skipped = computed(() => file.value?.processing.filter(r => r.state === 'skipped' && r.skipReason
	&& !(r.processor === transcriptionProcessor && r.skipReason === 'disabled')) ?? [])
const notRunnable: (string | null)[] = ['needs_connection', 'over_processor_limit', 'needs_model', 'needs_confirmation']
const runnable = (r: { processor: string, skipReason: string | null }) => r.processor !== transcriptionProcessor && !notRunnable.includes(r.skipReason)
const hasTranscript = computed(() => file.value?.attachments.some(a => a.provenance.source === 'transcript') ?? false)
const { transcript, captions, load: loadTranscript } = useFileTranscript(() => file.value?.id, () => hasTranscript.value)
const mediaElement = ref<HTMLMediaElement | null>(null)

async function reprocess(processor?: string) {
	const f = file.value
	if (!f) return
	reprocessing.value = true
	try {
		file.value = (await Api.reprocessFile({ path: { id: f.id }, query: processor ? { processor } : undefined })).data as FileDetail
	}
	catch (e) {
		notifyError(problemMessage(e))
	}
	finally {
		reprocessing.value = false
	}
}

const kind = computed(() => previewKind(file.value?.mimeType ?? ''))
const thumbnailBroken = ref(false)
watch(() => file.value?.thumbnailUrl, () => { thumbnailBroken.value = false })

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
			tags = (await Api.untagFile({ path: { fileId: f.id, tagId: tag.id } })).data.tags
		}
		for (const name of added) {
			tags = (await Api.tagFile({ path: { fileId: f.id }, body: { name } })).data.tags
		}
		f.tags = tags
		emit('changed', f)
	}
	catch (e) {
		notifyError(t('fileDetail.tagError'), e)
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
		file.value = (await Api.renameFile({ path: { id: f.id }, body: { name: newName.value, revision: f.revision } })).data as FileDetail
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

function onShareCreated(share: Share) {
	const f = file.value
	if (!f) return
	f.shares.push(share)
	emit('changed', f)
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
		file.value = (await Api.moveFile({ path: { id: f.id }, body: { folderId: destination, revision: f.revision } })).data as FileDetail
		moveOpen.value = false
		const name = destination ? path(destination).at(-1)?.name : t('files.title')
		toast.add({ title: t('move.moved', { name }), description: f.name, color: 'success', icon: 'i-lucide-check' })
		emit('moved', file.value)
	}
	catch (e) {
		notifyError(t('move.error'), e)
	}
	finally {
		moving.value = false
	}
}

const { data: info } = useAsyncData('instance', () => Api.getInstance().then(r => r.data))
const retentionDays = computed(() => info.value?.trashRetentionDays ?? 0)
const deleteOpen = ref(false)
const deleting = ref(false)

async function remove() {
	const f = file.value
	if (!f) return
	deleting.value = true
	try {
		await Api.trashFile({ path: { id: f.id } })
		deleteOpen.value = false
		emit('deleted', f, retentionDays.value > 0)
	}
	catch (e) {
		notifyError(t('fileDetail.deleteError'), e)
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
		...(file.value?.processing.some(r => r.state !== 'skipped') ? [{ label: t('fileDetail.regeneratePreview'), icon: 'i-lucide-rotate-cw', onSelect: () => reprocess() }] : []),
		...skipped.value.filter(runnable).map(r => ({ label: t('fileDetail.runProcessor', { name: r.name }), icon: 'i-lucide-play', onSelect: () => reprocess(r.processor) })),
	],
	[
		{ label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { deleteOpen.value = true } },
	],
])
</script>
