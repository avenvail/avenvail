<template>
	<section v-if="item" class="flex flex-col gap-2" data-testid="transcript">
		<div class="flex items-center gap-2">
			<h3 class="font-semibold text-highlighted">
				{{ t('transcription.transcript.title') }}
			</h3>
			<UBadge v-if="item.edited" color="neutral" variant="subtle" size="sm" data-testid="transcript-edited">
				{{ t('transcription.transcript.edited') }}
			</UBadge>
			<div class="flex-1" />
			<UDropdownMenu :items="menu" :content="{ align: 'end' }">
				<AppIconButton icon="i-lucide-ellipsis" size="xs" :label="t('transcription.transcript.actions')" data-testid="transcript-actions" />
			</UDropdownMenu>
		</div>
		<p v-if="details" class="text-meta text-muted" data-testid="transcript-details">
			{{ details }}
		</p>

		<UAlert
			v-if="item.state === 'outdated'"
			color="warning"
			variant="subtle"
			icon="i-lucide-file-clock"
			:title="t('transcription.transcript.outdated')"
			:description="t('transcription.transcript.outdatedHelp')"
			:actions="[
				{ label: t('transcription.status.retranscribe'), color: 'neutral', variant: 'outline', size: 'xs', onClick: () => openFor([fileId]) },
				{ label: t('transcription.transcript.discard'), color: 'neutral', variant: 'ghost', size: 'xs', onClick: () => { discardOpen = true } },
			]"
			data-testid="transcript-outdated"
		/>

		<template v-if="segments.length">
			<div class="flex flex-wrap items-center gap-2">
				<UInput
					v-model="query"
					size="sm"
					icon="i-lucide-search"
					:placeholder="t('transcription.transcript.find')"
					:aria-label="t('transcription.transcript.find')"
					class="flex-1 min-w-40"
					data-testid="transcript-find"
					@keydown.enter.prevent="step($event.shiftKey ? -1 : 1)"
				>
					<template v-if="query.trim()" #trailing>
						<span class="text-meta text-muted tabular-nums" aria-live="polite" data-testid="transcript-matches">
							{{ matches.length ? t('transcription.transcript.matchOf', { n: matchIndex + 1, total: matches.length }) : t('transcription.transcript.noMatches') }}
						</span>
					</template>
				</UInput>
				<AppIconButton icon="i-lucide-chevron-up" size="xs" :disabled="!matches.length" :label="t('transcription.transcript.previousMatch')" @click="step(-1)" />
				<AppIconButton icon="i-lucide-chevron-down" size="xs" :disabled="!matches.length" :label="t('transcription.transcript.nextMatch')" @click="step(1)" />
				<USwitch v-if="media" v-model="follow" size="sm" :label="t('transcription.transcript.follow')" data-testid="transcript-follow" />
			</div>

			<ol ref="list" class="max-h-96 overflow-y-auto rounded-md border border-default divide-y divide-default" data-testid="transcript-segments">
				<li
					v-for="s in segments"
					:key="s.id"
					:data-segment="s.id"
					class="group flex items-start gap-2 p-2"
					:class="{ 'bg-primary/10': s.id === activeId, 'ring-1 ring-inset ring-primary': s.id === currentMatch }"
					:aria-current="s.id === activeId ? 'true' : undefined"
				>
					<button
						type="button"
						class="shrink-0 rounded px-1 text-meta text-muted tabular-nums hover:text-highlighted focus-visible:outline-2 focus-visible:outline-primary disabled:cursor-default disabled:hover:text-muted"
						:disabled="!media"
						:aria-label="t('transcription.transcript.seek', { time: formatTimestamp(s.start) })"
						data-testid="transcript-seek"
						@click="seek(s)"
					>
						{{ formatTimestamp(s.start) }}
					</button>
					<form v-if="editing === s.id" class="flex-1 min-w-0 space-y-2" @submit.prevent="saveSegment(s)">
						<UTextarea
							v-model="draft"
							autoresize
							:rows="2"
							:maxlength="maxSegmentLength"
							:aria-label="t('transcription.transcript.segmentText', { time: formatTimestamp(s.start) })"
							class="w-full"
							autofocus
							data-testid="transcript-segment-input"
							@keydown.esc.prevent="editing = null"
							@keydown.enter.exact.prevent="saveSegment(s)"
						/>
						<div class="flex justify-end gap-2">
							<UButton size="xs" color="neutral" variant="ghost" @click="editing = null">
								{{ t('common.cancel') }}
							</UButton>
							<UButton type="submit" size="xs" :loading="saving" data-testid="transcript-segment-save">
								{{ t('common.save') }}
							</UButton>
						</div>
					</form>
					<template v-else>
						<p class="flex-1 min-w-0 text-sm break-words" :class="{ 'text-muted italic': !s.text }">
							<template v-if="s.text">
								<template v-for="(part, i) in highlightParts(s.text, query)" :key="i">
									<mark v-if="part.match" class="bg-warning/30 text-default rounded-sm">{{ part.text }}</mark>
									<template v-else>
										{{ part.text }}
									</template>
								</template>
							</template>
							<template v-else>
								{{ t('transcription.transcript.empty') }}
							</template>
						</p>
						<div class="flex shrink-0 gap-0.5 pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-within:opacity-100">
							<AppIconButton icon="i-lucide-copy" size="xs" :label="t('transcription.transcript.copySegment')" @click="copy(s.text)" />
							<AppIconButton
								v-if="editable"
								icon="i-lucide-pencil"
								size="xs"
								:label="t('transcription.transcript.editSegment', { time: formatTimestamp(s.start) })"
								data-testid="transcript-segment-edit"
								@click="startEditing(s)"
							/>
						</div>
					</template>
				</li>
			</ol>
		</template>

		<template v-else>
			<form v-if="editingText" class="space-y-2" @submit.prevent="saveText">
				<UTextarea v-model="draft" autoresize :rows="6" :maxrows="20" :aria-label="t('transcription.transcript.title')" class="w-full" autofocus data-testid="transcript-text-input" />
				<div class="flex justify-end gap-2">
					<UButton size="xs" color="neutral" variant="ghost" @click="editingText = false">
						{{ t('common.cancel') }}
					</UButton>
					<UButton type="submit" size="xs" :loading="saving" data-testid="transcript-text-save">
						{{ t('common.save') }}
					</UButton>
				</div>
			</form>
			<div v-else class="relative">
				<p class="max-h-96 overflow-y-auto rounded-md border border-default p-3 text-sm whitespace-pre-wrap break-words" data-testid="transcript-text">
					{{ item.document.text }}
				</p>
				<p class="mt-1 text-meta text-muted">
					{{ t('transcription.transcript.noTimings') }}
				</p>
			</div>
		</template>

		<AppConfirmDialog
			v-model:open="discardOpen"
			:title="t('transcription.transcript.discardTitle')"
			:confirm-label="t('transcription.transcript.discard')"
			:busy="discarding"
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

const props = defineProps<{
	fileId: string
	transcript: TranscriptItem | null
	media?: HTMLMediaElement | null
}>()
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
const query = ref('')
const matchIndex = ref(0)
const follow = ref(true)
const time = ref(0)
const list = ref<HTMLElement | null>(null)
const editing = ref<number | null>(null)
const editingText = ref(false)
const draft = ref('')
const saving = ref(false)
const discardOpen = ref(false)
const discarding = ref(false)

const matches = computed(() => matchingSegments(segments.value, query.value))
const currentMatch = computed(() => matches.value[matchIndex.value] ?? null)
const activeId = computed(() => props.media ? activeSegmentId(segments.value, time.value) : null)
watch(query, () => { matchIndex.value = 0 })

function languageName(code: string | null | undefined) {
	if (!code) return null
	try {
		return new Intl.DisplayNames([locale.value], { type: 'language' }).of(code) ?? code
	}
	catch {
		return code
	}
}

const details = computed(() => {
	const i = item.value
	if (!i) return ''
	const source = languageName(i.language)
	const output = languageName(i.outputLanguage)
	const language = source && output && output !== source ? t('transcription.transcript.translated', { source, output }) : (output ?? source)
	return [language, i.model, i.document.connection].filter(Boolean).join(' · ')
})

const menu = computed<DropdownMenuItem[][]>(() => {
	const base = `/api/v1/files/${props.fileId}/transcript`
	const downloads: DropdownMenuItem[] = [{ label: t('transcription.transcript.downloadTxt'), icon: 'i-lucide-file-text', to: `${base}.txt?download=1`, external: true }]
	if (item.value?.hasTimings) {
		downloads.push(
			{ label: t('transcription.transcript.downloadSrt'), icon: 'i-lucide-captions', to: `${base}.srt?download=1`, external: true },
			{ label: t('transcription.transcript.downloadVtt'), icon: 'i-lucide-captions', to: `${base}.vtt?download=1`, external: true },
		)
	}
	const actions: DropdownMenuItem[] = [{ label: t('transcription.transcript.copyAll'), icon: 'i-lucide-copy', onSelect: () => copy(item.value?.document.text ?? '') }]
	if (editable.value && !segments.value.length) {
		actions.push({ label: t('transcription.transcript.editText'), icon: 'i-lucide-pencil', onSelect: startEditingText })
	}
	actions.push({ label: t('transcription.transcript.discard'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { discardOpen.value = true } })
	return [actions, downloads]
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

function reveal(id: number | null) {
	if (id === null) return
	list.value?.querySelector(`[data-segment="${id}"]`)?.scrollIntoView({ block: 'nearest' })
}

watch(activeId, (id) => {
	if (follow.value && editing.value === null) reveal(id)
})

function step(delta: number) {
	const total = matches.value.length
	if (!total) return
	matchIndex.value = (matchIndex.value + delta + total) % total
	reveal(currentMatch.value)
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

function startEditing(segment: TranscriptSegment) {
	editing.value = segment.id
	draft.value = segment.text
}

function startEditingText() {
	editingText.value = true
	draft.value = item.value?.document.text ?? ''
}

async function save(call: () => Promise<{ data: TranscriptItem }>) {
	saving.value = true
	try {
		local.value = (await call()).data
		editing.value = null
		editingText.value = false
		emit('changed', local.value)
	}
	catch (e) {
		const code = (e as { data?: Problem }).data?.code
		if (code === 'transcript_changed' || code === 'transcript_outdated') {
			toast.add({ title: t('transcription.transcript.changed'), color: 'warning', icon: 'i-lucide-refresh-cw' })
			editing.value = null
			editingText.value = false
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

function saveSegment(segment: TranscriptSegment) {
	const revision = item.value!.revision
	return save(() => Api.editTranscriptSegment({ path: { fileId: props.fileId, segmentId: segment.id }, body: { revision, text: draft.value } }))
}

function saveText() {
	const revision = item.value!.revision
	return save(() => Api.editTranscriptText({ path: { fileId: props.fileId }, body: { revision, text: draft.value } }))
}

async function discard() {
	discarding.value = true
	try {
		await Api.deleteTranscript({ path: { fileId: props.fileId } })
		discardOpen.value = false
		emit('changed', null)
	}
	catch (e) {
		showError(t('transcription.transcript.discardError'), e)
	}
	finally {
		discarding.value = false
	}
}
</script>
