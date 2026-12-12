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
			{{ t('transcription.models.installAfterSave') }}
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
const list = ref<Api.TranscriptionModelsResponse | null>(null)
const loading = ref(false)
const error = ref<string | null>(null)

async function load() {
	loading.value = true
	error.value = null
	try {
		list.value = props.connectionId
			? (await Api.listTranscriptionModels({ path: { id: props.connectionId } })).data
			: props.draft
				? (await Api.listDraftTranscriptionModels({ body: props.draft })).data
				: null
	}
	catch (e) {
		error.value = t('transcription.models.listError', { reason: problemMessage(e) })
	}
	finally {
		loading.value = false
	}
}

onMounted(() => {
	if (props.connectionId) load()
})

const items = computed(() => {
	const models = list.value?.models ?? []
	const known = models.map(m => ({
		value: m.id,
		label: m.label,
		installed: m.status === 'installed',
		status: t(`transcription.models.status.${m.status}`),
	}))
	if (model.value && !known.some(k => k.value === model.value)) {
		known.unshift({ value: model.value, label: model.value, installed: false, status: list.value ? t('transcription.models.status.unknown') : '' })
	}
	return known.sort((a, b) => Number(b.installed) - Number(a.installed))
})

const current = computed(() => list.value ? items.value.find(i => i.value === model.value) : undefined)
</script>
