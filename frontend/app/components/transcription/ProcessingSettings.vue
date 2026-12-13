<template>
	<div class="space-y-4 pt-1" data-testid="transcription-settings">
		<AppDocsLink path="/transcription/transcribing" :label="t('transcription.processing.docs')" />
		<UFormField :label="t('transcription.processing.connection')" :help="t('transcription.processing.connectionHelp')">
			<ConnectionsConnectionSelect
				:model-value="connectionId ?? undefined"
				capability="transcription"
				:placeholder="t('transcription.processing.noConnection')"
				:disabled="choosing"
				size="sm"
				@update:model-value="choose"
			/>
		</UFormField>

		<template v-if="settings?.connection">
			<ConnectionsHostedDisclosure
				:key="`automatic-${settings.connection.id}`"
				:connection-id="settings.connection.id"
				use="automatic"
				:what="t('transcription.recordings')"
				@update:confirmed="reloadSettings"
			/>

			<form id="transcription-settings-form" class="grid gap-4 sm:grid-cols-2" @submit.prevent="save">
				<UFormField :label="t('transcription.processing.language')" :help="t('transcription.processing.languageHelp')">
					<UInput v-model="form.language" :placeholder="t('transcription.processing.detect')" class="w-full" data-testid="transcription-language" @blur="save" @keydown.enter.prevent="save" />
				</UFormField>
				<UFormField :label="t('transcription.processing.maxDuration')" :help="t('transcription.processing.maxDurationHelp')">
					<UInputNumber v-model="form.maxMinutes" :min="1" :max="1440" :step="5" :step-snapping="false" class="w-40" data-testid="transcription-max-duration" />
				</UFormField>
				<div class="space-y-2">
					<UCheckbox v-model="form.audio" :label="t('transcription.processing.audio')" data-testid="transcription-audio" />
					<UCheckbox v-model="form.video" :label="t('transcription.processing.video')" data-testid="transcription-video" />
				</div>
				<div class="space-y-2">
					<USwitch
						v-model="form.translate"
						:disabled="!settings.connection.canTranslate"
						:label="t('transcription.processing.translate')"
						:description="settings.connection.canTranslate ? undefined : t('transcription.processing.cantTranslate')"
						data-testid="transcription-translate"
					/>
					<USwitch
						v-model="form.allowMembers"
						:label="t('transcription.processing.allowMembers')"
						:description="settings.connection.destination?.hosted ? t('transcription.processing.allowMembersHosted') : t('transcription.processing.allowMembersLocal')"
						data-testid="transcription-allow-members"
					/>
				</div>
			</form>
			<ConnectionsHostedDisclosure
				v-if="form.allowMembers && settings.connection.destination?.hosted"
				:key="`member-${settings.connection.id}`"
				:connection-id="settings.connection.id"
				use="member"
				:what="t('transcription.recordings')"
				@update:confirmed="reloadSettings"
			/>

			<div v-if="summary && (summary.files || summary.editedSkipped || summary.pending)" class="rounded-md border border-default p-3 space-y-2" data-testid="transcription-retranscribe">
				<p class="text-sm">
					{{ t('transcription.processing.staleSummary', { n: summary.files, hours: formatHours(summary.seconds) }, summary.files) }}
					<span v-if="summary.editedSkipped" class="text-muted"> · {{ t('transcription.processing.editedSkipped', { n: summary.editedSkipped }, summary.editedSkipped) }}</span>
				</p>
				<p v-if="summary.pending" class="flex items-center gap-1.5 text-meta text-muted">
					<UIcon name="i-lucide-loader-circle" class="size-3.5 animate-spin" />
					{{ t('transcription.processing.retranscribing') }}
				</p>
				<UButton v-else-if="summary.files" size="sm" color="neutral" variant="outline" icon="i-lucide-refresh-cw" :disabled="unsaved" data-testid="transcription-retranscribe-open" @click="bulkOpen = true">
					{{ t('transcription.processing.reviewAndRetranscribe') }}
				</UButton>
			</div>
		</template>

		<AppConfirmDialog
			v-model:open="bulkOpen"
			:title="t('transcription.processing.retranscribeTitle', { n: summary?.files ?? 0 }, summary?.files ?? 0)"
			:confirm-label="t('transcription.processing.retranscribe')"
			:busy="bulkBusy"
			color="primary"
			confirm-testid="transcription-retranscribe-confirm"
			@confirm="retranscribe"
		>
			<div class="space-y-2 text-sm text-muted">
				<p>{{ t('transcription.processing.retranscribeHelp', { hours: formatHours(summary?.seconds ?? 0) }) }}</p>
				<p v-if="summary?.editedSkipped">
					{{ t('transcription.processing.editedSkipped', { n: summary.editedSkipped }, summary.editedSkipped) }}
				</p>
				<p v-if="hostedBulk" class="text-default" data-testid="transcription-retranscribe-hosted">
					{{ t('transcription.processing.retranscribeHosted', { hours: formatHours(summary?.seconds ?? 0), host: settings?.connection?.destination?.host ?? '' }) }}
				</p>
			</div>
		</AppConfirmDialog>
	</div>
</template>

<script setup lang="ts">
import { watchDebounced } from '@vueuse/core'
import * as Api from '~/api/generated'
import type { Problem, RetranscribeSummary, TranscriptionSettings } from '~/api/generated'

const props = defineProps<{
	processorId: string
	connectionId: string | null
}>()
const emit = defineEmits<{ changed: [] }>()

const { t } = useI18n()
const showError = useErrorToast()
const settings = ref<TranscriptionSettings | null>(null)
const summary = ref<RetranscribeSummary | null>(null)
const choosing = ref(false)
const saving = ref(false)
let queued = false
let unmounted = false
const bulkOpen = ref(false)
const bulkBusy = ref(false)
const form = reactive({ language: '', translate: false, audio: true, video: true, maxMinutes: 60 as number | undefined, allowMembers: true })

const hostedBulk = computed(() => !!settings.value?.connection?.destination?.hosted && !settings.value.connection.bulkConfirmed)

const dirty = computed(() => {
	const s = settings.value
	if (!s) return false
	return form.language.trim() !== (s.language ?? '') || form.translate !== s.translate || form.audio !== s.audio || form.video !== s.video
		|| (form.maxMinutes ?? 60) !== Math.round(s.maxDurationSeconds / 60) || form.allowMembers !== effectiveAllowMembers(s)
})

const unsaved = computed(() => saving.value || dirty.value)

function effectiveAllowMembers(s: TranscriptionSettings) {
	return s.allowMembers ?? !s.connection?.destination?.hosted
}

function fill(s: TranscriptionSettings) {
	settings.value = s
	form.language = s.language ?? ''
	form.translate = s.translate
	form.audio = s.audio
	form.video = s.video
	form.maxMinutes = Math.round(s.maxDurationSeconds / 60)
	form.allowMembers = effectiveAllowMembers(s)
}

function formatHours(seconds: number) {
	const hours = seconds / 3600
	const shown = hours < 10 ? Math.round(hours * 10) / 10 : Math.round(hours)
	return t('transcription.processing.hours', { n: shown }, shown === 1 ? 1 : 2)
}

let loadGeneration = 0

async function load() {
	const generation = ++loadGeneration
	try {
		const [s, b] = await Promise.all([Api.getTranscriptionSettings(), Api.getRetranscribeSummary().catch(() => null)])
		if (generation !== loadGeneration || unmounted) return
		fill(s.data)
		summary.value = b?.data ?? null
	}
	catch (e) {
		if (generation === loadGeneration && !unmounted) showError(t('transcription.processing.loadError'), e)
	}
}

async function reloadSettings() {
	try {
		const s = (await Api.getTranscriptionSettings()).data
		if (settings.value && !dirty.value) fill(s)
		else settings.value = s
	}
	catch {
		// The disclosure already reported its own failure.
	}
}

watch(() => props.connectionId, load, { immediate: true })

const pendingPoll = 5000
let pendingTimer: ReturnType<typeof setTimeout> | undefined

async function refreshSummary() {
	const result = await Api.getRetranscribeSummary().catch(() => null)
	if (result && !unmounted) summary.value = result.data
}

function pollWhilePending() {
	clearTimeout(pendingTimer)
	pendingTimer = summary.value?.pending && !unmounted
		? setTimeout(async () => {
				await refreshSummary()
				pollWhilePending()
			}, pendingPoll)
		: undefined
}

watch(() => summary.value?.pending, pollWhilePending)

onBeforeUnmount(() => {
	unmounted = true
	clearTimeout(pendingTimer)
})

async function choose(id: string | undefined) {
	choosing.value = true
	try {
		await Api.chooseProcessorConnection({ path: { id: props.processorId }, body: { connectionId: id ?? null } })
		emit('changed')
	}
	catch (e) {
		showError(t('processing.saveError'), e)
	}
	finally {
		choosing.value = false
	}
}

watch(() => [form.audio, form.video, form.translate, form.allowMembers], save)
watchDebounced(() => form.maxMinutes, save, { debounce: 600 })

async function save() {
	if (saving.value) {
		queued = true
		return
	}
	if (!dirty.value) return
	saving.value = true
	try {
		const { data } = await Api.updateTranscriptionSettings({
			body: {
				language: form.language.trim() || null,
				translate: form.translate,
				audio: form.audio,
				video: form.video,
				maxDurationSeconds: (form.maxMinutes ?? 60) * 60,
				allowMembers: form.allowMembers,
			},
		})
		settings.value = data
		if (!dirty.value) fill(data)
		emit('changed')
		await refreshSummary()
	}
	catch (e) {
		showError(t('processing.saveError'), e)
	}
	finally {
		saving.value = false
		if (queued) {
			queued = false
			void save()
		}
	}
}

async function retranscribe() {
	if (unsaved.value) return
	bulkBusy.value = true
	try {
		const destination = hostedBulk.value ? settings.value?.connection?.destination?.origin ?? null : null
		const connection = settings.value?.connection
		summary.value = (await Api.retranscribe({ body: { destination, connectionId: connection?.id ?? null, revision: connection?.revision ?? null, review: summary.value?.review ?? null } })).data
		bulkOpen.value = false
		emit('changed')
	}
	catch (e) {
		if ((e as { data?: Problem }).data?.code === 'transcription_review_changed') {
			bulkOpen.value = false
			await refreshSummary()
			showError(t('transcription.processing.reviewChanged'))
		}
		else {
			showError(t('transcription.processing.retranscribeError'), e)
		}
	}
	finally {
		bulkBusy.value = false
	}
}
</script>
