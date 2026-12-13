<template>
	<section v-if="item" class="flex flex-1 min-h-0 flex-col gap-3" :aria-label="t('transcription.transcript.title')" data-testid="transcript">
		<UAlert
			v-if="item.state === 'outdated'"
			color="warning"
			variant="subtle"
			icon="i-lucide-file-clock"
			:title="t('transcription.transcript.outdated')"
			:description="t('transcription.transcript.outdatedHelp')"
			:actions="[
				...(canRetranscribe ? [{ label: t('transcription.status.retranscribe'), color: 'neutral' as const, variant: 'outline' as const, size: 'xs' as const, onClick: () => openFor([fileId]) }] : []),
				{ label: t('transcription.transcript.discard'), color: 'neutral', variant: 'ghost', size: 'xs', onClick: askDiscard },
			]"
			class="shrink-0"
			data-testid="transcript-outdated"
		/>

		<div class="flex shrink-0 items-center gap-1" data-testid="transcript-toolbar">
			<UInput
				v-if="segments.length"
				v-model="query"
				size="sm"
				icon="i-lucide-search"
				:placeholder="t('transcription.transcript.find')"
				:aria-label="t('transcription.transcript.find')"
				class="flex-1 min-w-0"
				:ui="{ base: searching ? 'pe-28' : undefined, trailing: 'pe-1 gap-0.5' }"
				data-testid="transcript-find"
				@keydown.enter.prevent="step($event.shiftKey ? -1 : 1)"
				@keydown.esc="clearQuery"
			>
				<template v-if="searching" #trailing>
					<span class="px-1 text-meta text-muted tabular-nums whitespace-nowrap" aria-live="polite" data-testid="transcript-matches">
						{{ matches.length ? t('transcription.transcript.matchOf', { n: matchIndex + 1, total: matches.length }) : t('transcription.transcript.noMatches') }}
					</span>
					<AppIconButton icon="i-lucide-chevron-up" size="xs" :disabled="!matches.length" :label="t('transcription.transcript.previousMatch')" @click="step(-1)" />
					<AppIconButton icon="i-lucide-chevron-down" size="xs" :disabled="!matches.length" :label="t('transcription.transcript.nextMatch')" @click="step(1)" />
				</template>
			</UInput>
			<p v-else class="flex-1 min-w-0 text-meta text-muted">
				{{ t('transcription.transcript.noTimingsShort') }}
			</p>
			<AppIconButton
				v-if="media && segments.length"
				icon="i-lucide-locate-fixed"
				size="sm"
				:color="follow ? 'primary' : 'neutral'"
				:class="{ 'bg-primary/10': follow }"
				:label="t('transcription.transcript.follow')"
				:aria-pressed="follow"
				data-testid="transcript-follow"
				@click="follow = !follow"
			/>
			<UDropdownMenu :items="menu" :content="{ align: 'end' }">
				<AppIconButton icon="i-lucide-ellipsis" size="sm" :label="t('transcription.transcript.actions')" data-testid="transcript-actions" />
			</UDropdownMenu>
		</div>

		<ol
			v-if="segments.length"
			ref="list"
			class="relative flex flex-1 min-h-40 flex-col gap-1 overflow-y-auto overscroll-contain"
			:aria-label="t('transcription.transcript.title')"
			data-testid="transcript-segments"
			@scroll.passive="onScroll"
		>
			<li
				v-for="s in segments"
				:key="s.id"
				:data-segment="s.id"
				tabindex="-1"
				class="group relative flex items-baseline gap-2.5 rounded-md px-2 py-1 transition-colors focus:outline-none motion-reduce:transition-none"
				:class="[
					s.id === activeId ? 'bg-primary/10' : media ? 'hover:bg-elevated/60' : '',
					{ 'ring-1 ring-inset ring-primary/60': s.id === currentMatch },
				]"
				:aria-current="s.id === activeId ? 'true' : undefined"
			>
				<button
					type="button"
					class="shrink-0 rounded-sm text-start text-meta tabular-nums focus-visible:outline-2 focus-visible:outline-primary disabled:cursor-default"
					:class="[stampWidth, s.id === activeId ? 'font-medium text-highlighted' : 'text-muted enabled:hover:text-highlighted']"
					:disabled="!media"
					:aria-label="t('transcription.transcript.seek', { time: formatTimestamp(s.start) })"
					data-testid="transcript-seek"
					@click="seek(s)"
				>
					{{ formatTimestamp(s.start) }}
				</button>
				<form v-if="session?.segmentId === s.id" class="flex-1 min-w-0 space-y-2 py-1" @submit.prevent="save">
					<UTextarea
						v-model="session.draft"
						autoresize
						:readonly="saving"
						:rows="2"
						:maxlength="maxSegmentLength"
						:aria-label="t('transcription.transcript.segmentText', { time: formatTimestamp(s.start) })"
						class="w-full"
						autofocus
						data-testid="transcript-segment-input"
						@keydown.esc.prevent="cancel"
						@keydown.enter.exact.prevent="save"
					/>
					<div class="flex justify-end gap-2">
						<UButton size="xs" color="neutral" variant="ghost" :disabled="saving" @click="cancel">
							{{ t('common.cancel') }}
						</UButton>
						<UButton type="submit" size="xs" :loading="saving" data-testid="transcript-segment-save">
							{{ t('common.save') }}
						</UButton>
					</div>
				</form>
				<template v-else>
					<p class="flex-1 min-w-0 text-sm/6 break-words" :class="s.text ? 'text-default' : 'text-muted italic'">
						<template v-if="s.text">
							<template v-for="(part, i) in highlightParts(s.text, query)" :key="i">
								<mark v-if="part.match" class="rounded-sm bg-warning/30 text-default">{{ part.text }}</mark>
								<template v-else>
									{{ part.text }}
								</template>
							</template>
						</template>
						<template v-else>
							{{ t('transcription.transcript.empty') }}
						</template>
					</p>
					<div
						class="pointer-events-none absolute end-1 top-1 flex gap-0.5 rounded-md bg-default opacity-0 shadow-xs ring ring-default transition-opacity group-hover:pointer-events-auto group-hover:opacity-100 group-focus-within:pointer-events-auto group-focus-within:opacity-100 motion-reduce:transition-none"
						data-testid="transcript-segment-actions"
					>
						<AppIconButton icon="i-lucide-copy" size="xs" :label="t('transcription.transcript.copySegment')" @click="copy(s.text)" />
						<AppIconButton
							v-if="editable"
							icon="i-lucide-pencil"
							size="xs"
							:label="t('transcription.transcript.editSegment', { time: formatTimestamp(s.start) })"
							:disabled="saving"
							data-testid="transcript-segment-edit"
							@click="startEditing(s)"
						/>
					</div>
				</template>
			</li>
		</ol>

		<template v-else>
			<form v-if="session && session.segmentId === null" class="flex flex-1 min-h-40 flex-col gap-2" @submit.prevent="save">
				<UTextarea v-model="session.draft" autoresize :readonly="saving" :rows="6" :maxrows="20" :aria-label="t('transcription.transcript.title')" class="w-full" autofocus data-testid="transcript-text-input" @keydown.esc.prevent="cancel" />
				<div class="flex justify-end gap-2">
					<UButton size="xs" color="neutral" variant="ghost" :disabled="saving" @click="cancel">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" size="xs" :loading="saving" data-testid="transcript-text-save">
						{{ t('common.save') }}
					</UButton>
				</div>
			</form>
			<div v-else ref="list" class="flex-1 min-h-40 overflow-y-auto overscroll-contain px-2" @scroll.passive="onScroll">
				<p class="text-sm/6 whitespace-pre-wrap break-words" data-testid="transcript-text">
					{{ item.document.text }}
				</p>
			</div>
		</template>

		<UModal v-model:open="infoOpen" :title="t('transcription.transcript.info')" :ui="{ content: 'sm:max-w-sm' }">
			<template #body>
				<dl class="grid grid-cols-[7rem_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm tabular-nums" data-testid="transcript-details">
					<template v-for="row in infoRows" :key="row.label">
						<dt class="text-muted">
							{{ row.label }}
						</dt>
						<dd class="break-words" :data-testid="row.testid">
							{{ row.value }}
						</dd>
					</template>
				</dl>
				<p v-if="!segments.length" class="mt-4 text-meta text-muted">
					{{ t('transcription.transcript.noTimings') }}
				</p>
			</template>
		</UModal>

		<AppConfirmDialog
			:open="discardTarget !== null"
			:title="t('transcription.transcript.discardTitle')"
			:confirm-label="t('transcription.transcript.discard')"
			:busy="discarding"
			@update:open="open => { if (!open) discardTarget = null }"
			@confirm="discard"
		>
			<p class="text-sm">
				{{ t('transcription.transcript.discardBody') }}
			</p>
		</AppConfirmDialog>
	</section>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'
import type { TranscriptItem, TranscriptSegment } from '~/api/generated'
import type { Problem } from '~/composables/useApi'

const props = withDefaults(defineProps<{
	fileId: string
	transcript: TranscriptItem | null
	media?: HTMLMediaElement | null
	/** Whether the transcript is on screen; scroll position is restored when it comes back. */
	visible?: boolean
	/** Whether Transcribe again is offered: the file can be transcribed and nothing is running. */
	canRetranscribe?: boolean
	/** The generated segments attachment, offered as a JSON download. */
	segmentsUrl?: string | null
}>(), { media: null, visible: true, canRetranscribe: false, segmentsUrl: null })
const emit = defineEmits<{ changed: [transcript: TranscriptItem | null] }>()

const { t, locale } = useI18n()
const toast = useToast()
const showError = useErrorToast()
const { openFor } = useTranscribeDialog()

const maxSegmentLength = 2000
const local = ref<TranscriptItem | null>(null)
const item = computed(() => local.value ?? props.transcript)
watch(() => props.transcript, () => { local.value = null })

const segments = computed(() => item.value?.document.segments ?? [])
const editable = computed(() => item.value?.state === 'current')
const stampWidth = computed(() => segments.value.some(s => s.start >= 3600) ? 'w-14' : 'w-10')
const query = ref('')
const searching = computed(() => query.value.trim().length > 0)
const matchIndex = ref(0)
const follow = ref(true)
const time = ref(0)
const list = ref<HTMLElement | null>(null)
const infoOpen = ref(false)
/** One correction in progress, bound to the file and revision it started from; `segmentId` is null for a transcript without timings. */
interface EditSession { fileId: string, revision: number, segmentId: number | null, draft: string }
const session = ref<EditSession | null>(null)
const saving = ref(false)
const discardTarget = ref<{ fileId: string, revision: number } | null>(null)
const discarding = ref(false)
let disposed = false
let scrollTop = 0
let hiddenActiveId: number | null = null
onBeforeUnmount(() => { disposed = true })

const matches = computed(() => matchingSegments(segments.value, query.value))
const currentMatch = computed(() => matches.value[matchIndex.value] ?? null)
const activeId = computed(() => props.media ? activeSegmentId(segments.value, time.value) : null)
watch(query, () => { matchIndex.value = 0 })
watch(() => matches.value.length, (total) => {
	if (matchIndex.value >= total) matchIndex.value = Math.max(0, total - 1)
})

function languageName(code: string | null | undefined) {
	if (!code) return null
	try {
		return new Intl.DisplayNames([locale.value], { type: 'language' }).of(code) ?? code
	}
	catch {
		return code
	}
}

const infoRows = computed(() => {
	const i = item.value
	if (!i) return []
	const source = languageName(i.language)
	const output = languageName(i.outputLanguage)
	const language = source && output && output !== source ? t('transcription.transcript.translated', { source, output }) : (output ?? source)
	const duration = formatMediaDuration(i.duration != null ? i.duration * 1000 : null)
	const rows: { label: string, value: string, testid?: string }[] = [
		{ label: t('transcription.transcript.infoLanguage'), value: language ?? t('transcription.transcript.infoUnknown') },
		{ label: t('transcription.transcript.infoModel'), value: i.model ?? t('transcription.transcript.infoUnknown') },
	]
	if (i.engine) rows.push({ label: t('transcription.transcript.infoEngine'), value: i.engine })
	if (i.document.connection) rows.push({ label: t('transcription.transcript.infoConnection'), value: i.document.connection })
	if (duration) rows.push({ label: t('fileDetail.duration'), value: duration })
	if (segments.value.length) rows.push({ label: t('transcription.transcript.infoLines'), value: String(segments.value.length) })
	rows.push({ label: t('transcription.transcript.infoCreated'), value: formatDate(i.createdAt) })
	rows.push({
		label: t('transcription.transcript.edited'),
		value: i.edited ? t('transcription.transcript.editedOn', { date: formatDate(i.updatedAt) }) : t('transcription.transcript.notEdited'),
		testid: i.edited ? 'transcript-edited' : undefined,
	})
	return rows
})

const menu = computed<DropdownMenuItem[][]>(() => {
	const base = `/api/v1/files/${props.fileId}/transcript`
	const actions: DropdownMenuItem[] = [
		{ label: t('transcription.transcript.copyAll'), icon: 'i-lucide-copy', onSelect: () => copy(item.value?.document.text ?? '') },
		{ label: t('transcription.transcript.info'), icon: 'i-lucide-info', onSelect: () => { infoOpen.value = true } },
	]
	if (editable.value && !segments.value.length) {
		actions.push({ label: t('transcription.transcript.editText'), icon: 'i-lucide-pencil', disabled: saving.value, onSelect: startEditingText })
	}
	const downloads: DropdownMenuItem[] = [{ label: t('transcription.transcript.downloadTxt'), icon: 'i-lucide-file-text', to: `${base}.txt?download=1`, external: true }]
	if (item.value?.hasTimings) {
		downloads.push(
			{ label: t('transcription.transcript.downloadSrt'), icon: 'i-lucide-captions', to: `${base}.srt?download=1`, external: true },
			{ label: t('transcription.transcript.downloadVtt'), icon: 'i-lucide-captions', to: `${base}.vtt?download=1`, external: true },
		)
	}
	if (props.segmentsUrl) {
		downloads.push({ label: t('transcription.transcript.downloadSegments'), icon: 'i-lucide-file-json', to: `${props.segmentsUrl}?download=1`, external: true })
	}
	const manage: DropdownMenuItem[] = []
	if (props.canRetranscribe) manage.push({ label: t('transcription.status.retranscribe'), icon: 'i-lucide-audio-lines', onSelect: () => openFor([props.fileId]) })
	manage.push({ label: t('transcription.transcript.discard'), icon: 'i-lucide-trash-2', color: 'error', disabled: saving.value, onSelect: askDiscard })
	return [actions, downloads, manage]
})

function onTime() {
	time.value = props.media?.currentTime ?? 0
}

watch(() => props.media, (media, previous) => {
	previous?.removeEventListener('timeupdate', onTime)
	previous?.removeEventListener('seeked', onTime)
	media?.addEventListener('timeupdate', onTime)
	media?.addEventListener('seeked', onTime)
	onTime()
}, { immediate: true })
onBeforeUnmount(() => {
	props.media?.removeEventListener('timeupdate', onTime)
	props.media?.removeEventListener('seeked', onTime)
})

function onScroll() {
	if (props.visible && list.value) scrollTop = list.value.scrollTop
}

/** Scrolls only the transcript list, so following playback never moves the rest of the panel. */
function reveal(id: number | null) {
	const box = list.value
	const row = id === null ? null : box?.querySelector<HTMLElement>(`[data-segment="${id}"]`)
	if (!box || !row) return
	const top = row.offsetTop
	const bottom = top + row.offsetHeight
	if (top < box.scrollTop) box.scrollTop = Math.max(top - 8, 0)
	else if (bottom > box.scrollTop + box.clientHeight) box.scrollTop = bottom - box.clientHeight + 8
}

watch(activeId, (id) => {
	if (follow.value && !session.value && props.visible) reveal(id)
})

watch(follow, (on) => {
	if (on) reveal(activeId.value)
})

watch(() => props.visible, async (visible) => {
	if (!visible) {
		hiddenActiveId = activeId.value
		return
	}
	await nextTick()
	if (list.value) list.value.scrollTop = scrollTop
	if (follow.value && !session.value && activeId.value !== hiddenActiveId) reveal(activeId.value)
})

function step(delta: number) {
	const total = matches.value.length
	if (!total) return
	matchIndex.value = (matchIndex.value + delta + total) % total
	reveal(currentMatch.value)
}

function clearQuery(event: KeyboardEvent) {
	if (!query.value) return
	event.preventDefault()
	query.value = ''
}

function seek(segment: TranscriptSegment) {
	if (!props.media) return
	seekMedia(props.media, segment.start)
	onTime()
}

async function copy(text: string) {
	try {
		await navigator.clipboard.writeText(text)
		toast.add({ title: t('transcription.transcript.copied'), color: 'success', icon: 'i-lucide-copy' })
	}
	catch {
		toast.add({ title: t('transcription.transcript.copyError'), color: 'warning', icon: 'i-lucide-clipboard-x' })
	}
}

function begin(segmentId: number | null, draft: string) {
	const current = item.value
	if (!current || saving.value) return
	session.value = { fileId: props.fileId, revision: current.revision, segmentId, draft }
}

function startEditing(segment: TranscriptSegment) {
	begin(segment.id, segment.text)
}

function startEditingText() {
	begin(null, item.value?.document.text ?? '')
}

function cancel() {
	if (!saving.value) session.value = null
}

async function save() {
	const edit = session.value
	if (!edit || saving.value) return
	const { fileId, revision, segmentId, draft: text } = edit
	saving.value = true
	try {
		const { data } = segmentId === null
			? await Api.editTranscriptText({ path: { fileId }, body: { revision, text } })
			: await Api.editTranscriptSegment({ path: { fileId, segmentId }, body: { revision, text } })
		if (disposed || fileId !== props.fileId) return
		local.value = data
		if (session.value === edit) session.value = null
		emit('changed', data)
	}
	catch (e) {
		if (disposed || fileId !== props.fileId) return
		const code = (e as { data?: Problem }).data?.code
		if (code === 'transcript_changed' || code === 'transcript_outdated') {
			toast.add({ title: t('transcription.transcript.changed'), color: 'warning', icon: 'i-lucide-refresh-cw' })
			if (session.value === edit) session.value = null
			local.value = null
			emit('changed', null)
		}
		else {
			showError(t('transcription.transcript.saveError'), e)
		}
	}
	finally {
		saving.value = false
	}
}

function askDiscard() {
	const current = item.value
	if (current && !saving.value) discardTarget.value = { fileId: props.fileId, revision: current.revision }
}

async function discard() {
	const target = discardTarget.value
	if (!target) return
	discarding.value = true
	try {
		await Api.deleteTranscript({ path: { fileId: target.fileId }, query: { revision: target.revision } })
		discardTarget.value = null
		if (!disposed && target.fileId === props.fileId) emit('changed', null)
	}
	catch (e) {
		const code = (e as { data?: Problem }).data?.code
		discardTarget.value = null
		if (code === 'transcript_changed') {
			toast.add({ title: t('transcription.transcript.changed'), color: 'warning', icon: 'i-lucide-refresh-cw' })
			if (!disposed && target.fileId === props.fileId) emit('changed', null)
		}
		else {
			showError(t('transcription.transcript.discardError'), e)
		}
	}
	finally {
		discarding.value = false
	}
}
</script>
