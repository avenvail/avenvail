<template>
	<div class="space-y-1.5 w-full" data-testid="transcription-model-picker">
		<USelectMenu
			:id="id"
			v-model="model"
			:items="items"
			value-key="value"
			:loading="loading"
			:search-input="false"
			:placeholder="t('transcription.models.choose')"
			class="w-full"
			data-testid="transcription-model-select"
			@update:open="(open: boolean) => { if (open && !list && !loading) load() }"
		>
			<template #item-label="{ item }">
				<span class="truncate">{{ item.label }}</span>
				<span class="text-meta ms-2" :class="item.installed ? 'text-success' : 'text-muted'">{{ item.status }}</span>
			</template>
		</USelectMenu>
		<p v-if="error" class="text-meta text-warning flex items-start gap-1" data-testid="transcription-model-error">
			<UIcon name="i-lucide-triangle-alert" class="size-3.5 shrink-0 mt-0.5" />
			{{ error }}
		</p>
		<p v-else-if="current && !current.installed" class="text-meta text-muted" data-testid="transcription-model-not-installed">
			{{ connectionId ? t('transcription.models.notInstalled') : t('transcription.models.installAfterSave') }}
		</p>
		<p v-else-if="list && !items.length" class="text-meta text-muted" data-testid="transcription-model-none-installed">
			{{ t('transcription.models.noneInstalled') }}
		</p>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{
	connectionId?: string
	draft?: ConnectionDraft
	id?: string
}>()
const model = defineModel<string | undefined>()

const { t } = useI18n()
const shared = useTranscriptionModels(() => props.connectionId)
const draftList = ref<Api.TranscriptionModelsResponse | null>(null)
const list = computed(() => props.connectionId ? shared.list.value : draftList.value)
const loading = ref(false)
const error = ref<string | null>(null)

let generation = 0

async function load() {
	const mine = ++generation
	loading.value = true
	error.value = null
	try {
		if (props.connectionId) await shared.load()
		else if (props.draft) {
			const { data } = await Api.listDraftTranscriptionModels({ body: props.draft })
			if (mine === generation) draftList.value = data
		}
	}
	catch (e) {
		if (mine === generation) error.value = t('transcription.models.listError', { reason: problemMessage(e) })
	}
	finally {
		if (mine === generation) loading.value = false
	}
}

onMounted(() => {
	if (props.connectionId) load()
})

watch(() => {
	const draft = props.draft
	if (!draft) return null
	const { model: _, ...settings } = (draft.settings ?? {}) as Record<string, unknown>
	return JSON.stringify({ ...draft, settings })
}, () => {
	generation++
	draftList.value = null
	error.value = null
	loading.value = false
})

watch(() => props.connectionId, (id) => {
	generation++
	error.value = null
	loading.value = false
	if (id) load()
})

const items = computed(() => {
	const models = list.value?.models ?? []
	const offered = models
		.filter(m => m.status === 'installed')
		.map(m => ({ value: m.id, label: m.label, installed: true, status: t('transcription.models.status.installed') }))
	if (model.value && !offered.some(k => k.value === model.value)) {
		const chosen = models.find(m => m.id === model.value)
		offered.push({
			value: model.value,
			label: chosen?.label ?? model.value,
			installed: false,
			status: list.value ? t(`transcription.models.status.${chosen?.status ?? 'unknown'}`) : '',
		})
	}
	return offered
})

const current = computed(() => list.value ? items.value.find(i => i.value === model.value) : undefined)
</script>
