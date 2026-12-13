<template>
	<UModal v-model:open="open" :title="title" data-testid="transcribe-dialog">
		<template #body>
			<div v-if="loading" class="flex items-center gap-2 text-sm text-muted">
				<UIcon name="i-lucide-loader-circle" class="size-4 animate-spin" />
				{{ t('transcription.dialog.loading') }}
			</div>
			<UAlert v-else-if="loadError" color="error" variant="subtle" icon="i-lucide-circle-alert" :title="t('transcription.dialog.loadError')" :description="loadError" />
			<div v-else-if="options && !options.connections.length" class="space-y-2 text-sm text-muted" data-testid="transcribe-no-connection">
				<p>{{ t('transcription.dialog.noConnection') }}</p>
				<UButton to="/automations/connections" size="sm" color="neutral" variant="outline" icon="i-lucide-plus" @click="open = false">
					{{ t('transcription.dialog.addConnection') }}
				</UButton>
			</div>
			<form v-else-if="options" id="transcribe-form" class="space-y-4" @submit.prevent="submit">
				<p v-if="options.active && single" class="flex items-center gap-2 text-sm text-muted" data-testid="transcribe-running">
					<UIcon name="i-lucide-loader-circle" class="size-4 animate-spin" />
					{{ t('transcription.dialog.running') }}
				</p>
				<UFormField :label="t('transcription.dialog.connection')">
					<USelect v-model="connectionId" :items="connectionItems" value-key="value" class="w-full" data-testid="transcribe-connection" />
				</UFormField>
				<div class="grid gap-4 sm:grid-cols-2">
					<UFormField :label="t('transcription.processing.language')" :help="t('transcription.processing.languageHelp')">
						<UInput v-model="language" :placeholder="t('transcription.processing.detect')" class="w-full" data-testid="transcribe-language" />
					</UFormField>
					<USwitch
						v-model="translate"
						class="sm:pt-7"
						:disabled="!chosen?.canTranslate"
						:label="t('transcription.processing.translate')"
						:description="chosen?.canTranslate ? undefined : t('transcription.processing.cantTranslate')"
						data-testid="transcribe-translate"
					/>
				</div>
				<p v-if="single && options.duration != null" class="text-sm text-muted" data-testid="transcribe-duration">
					{{ t('transcription.dialog.duration', { duration: formatMediaDuration(options.duration * 1000) }) }}
				</p>
				<p v-if="chosen?.destination" class="flex items-start gap-2 text-sm" :class="chosen.destination.hosted ? 'text-default' : 'text-muted'" data-testid="transcribe-destination">
					<UIcon :name="chosen.destination.hosted ? 'i-lucide-globe' : 'i-lucide-server'" class="size-4 shrink-0 mt-0.5" />
					<span>{{ chosen.destination.hosted
						? t('connections.hostedDisclosure.hosted', { provider: chosen.provider, host: chosen.destination.host, what: t('transcription.recordings') })
						: t('connections.hostedDisclosure.local', { host: chosen.destination.host, what: t('transcription.recordings') }) }}</span>
				</p>
				<div v-if="editedWarning" class="space-y-2 rounded-md border border-warning/40 bg-warning/5 p-3" data-testid="transcribe-edited">
					<p class="text-sm">
						{{ single ? t(options.transcript?.outdated ? 'transcription.dialog.outdatedWarning' : 'transcription.dialog.editedWarning') : t('transcription.dialog.editedWarningMany') }}
					</p>
					<UCheckbox v-model="overwriteEdited" :label="t('transcription.dialog.overwriteEdited')" data-testid="transcribe-overwrite" />
				</div>
			</form>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.cancel') }}
				</UButton>
				<UButton
					v-if="options?.connections.length"
					type="submit"
					form="transcribe-form"
					icon="i-lucide-audio-lines"
					:loading="busy"
					:disabled="busy || !connectionId || (single && editedWarning && !overwriteEdited)"
					data-testid="transcribe-submit"
				>
					{{ t('transcription.dialog.submit') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'
import type { TranscribeOptions } from '~/api/generated'
import type { Problem } from '~/composables/useApi'

const emit = defineEmits<{ started: [fileIds: string[]] }>()

const { t } = useI18n()
const toast = useToast()
const showError = useErrorToast()
const { fileIds, open } = useTranscribeDialog()

const options = ref<TranscribeOptions | null>(null)
const loading = ref(false)
const loadError = ref<string | null>(null)
const busy = ref(false)
const connectionId = ref<string | undefined>()
const language = ref('')
const translate = ref(false)
const overwriteEdited = ref(false)

const single = computed(() => fileIds.value.length === 1)
const title = computed(() => single.value && options.value?.transcript
	? t('transcription.dialog.retranscribeTitle')
	: t('transcription.dialog.title', { n: fileIds.value.length }, fileIds.value.length))
const chosen = computed(() => options.value?.connections.find(c => c.id === connectionId.value))
const editedWarning = computed(() => single.value ? !!options.value?.transcript && (options.value.transcript.edited || options.value.transcript.outdated) : fileIds.value.length > 1)
const connectionItems = computed(() => options.value?.connections.map(c => ({
	value: c.id,
	label: c.instanceDefault
		? t('transcription.dialog.instanceDefault', { model: c.model ?? c.name })
		: c.model ? `${c.name} · ${c.model}` : c.name,
})) ?? [])

watch(chosen, (c) => {
	if (!c?.canTranslate) translate.value = false
})

let loadGeneration = 0

watch(fileIds, async (ids) => {
	if (!ids.length) return
	const generation = ++loadGeneration
	options.value = null
	loadError.value = null
	overwriteEdited.value = false
	loading.value = true
	try {
		const { data } = await Api.getTranscribeOptions({ path: { fileId: ids[0]! } })
		if (generation !== loadGeneration) return
		options.value = data
		connectionId.value = data.defaultConnectionId ?? undefined
		language.value = data.defaultLanguage ?? ''
		translate.value = data.defaultTranslate
	}
	catch (e) {
		if (generation === loadGeneration) loadError.value = problemMessage(e)
	}
	finally {
		if (generation === loadGeneration) loading.value = false
	}
}, { immediate: true })

async function submit() {
	const connection = chosen.value
	if (!connection) return
	busy.value = true
	const ids = [...fileIds.value]
	const started: string[] = []
	let keptEdited = 0
	let failure: unknown = null
	try {
		for (const fileId of ids) {
			try {
				await Api.transcribeFile({
					path: { fileId },
					body: {
						connectionId: connection.id,
						language: language.value.trim() || null,
						translate: translate.value,
						overwriteEdited: overwriteEdited.value,
						destination: connection.destination?.hosted ? connection.destination.origin : null,
					},
				})
				started.push(fileId)
			}
			catch (e) {
				if ((e as { data?: Problem }).data?.code === 'transcript_edited') keptEdited++
				else failure ??= e
			}
		}
		if (started.length) {
			toast.add({
				title: t('transcription.dialog.started', { n: started.length }, started.length),
				description: keptEdited ? t('transcription.dialog.keptEdited', { n: keptEdited }, keptEdited) : undefined,
				color: 'success',
				icon: 'i-lucide-audio-lines',
			})
			emit('started', started)
		}
		else if (keptEdited && !failure) {
			toast.add({
				title: t('transcription.dialog.noneStarted'),
				description: t('transcription.dialog.keptEdited', { n: keptEdited }, keptEdited),
				color: 'warning',
				icon: 'i-lucide-pencil',
			})
		}
		if (failure) showError(t('transcription.dialog.error'), failure)
		else open.value = false
	}
	finally {
		busy.value = false
	}
}
</script>
