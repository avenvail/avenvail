<template>
	<div class="space-y-1">
		<UInputMenu
			:id="id"
			v-model="model"
			v-model:search-term="search"
			:items="items"
			value-key="value"
			multiple
			:create-item="{ position: 'bottom', when: 'always' }"
			:placeholder="model.length ? undefined : (placeholder ?? t('fileTypes.placeholder'))"
			:disabled="disabled || model.length >= max"
			:size="size"
			class="w-full"
			data-testid="file-types"
			@create="create"
		/>
		<p v-if="invalid" class="text-meta text-error" role="alert">
			{{ t('fileTypes.invalid', { value: invalid }) }}
		</p>
	</div>
</template>

<script setup lang="ts">
const props = withDefaults(defineProps<{ id?: string, placeholder?: string, disabled?: boolean, max?: number, size?: 'xs' | 'sm' | 'md' | 'lg' | 'xl' }>(), { max: 20 })
const model = defineModel<string[]>({ default: () => [] })
const { t } = useI18n()

const search = ref('')
const invalid = ref<string | null>(null)

const items = computed(() => [
	...fileTypePresets.map(p => ({ label: fileTypeLabel(t, p), value: p, icon: fileTypeIcons[p] })),
	...model.value.filter(v => !isFileTypePreset(v)).map(v => ({ label: v, value: v, icon: 'i-lucide-file' })),
])

watch(search, () => { invalid.value = null })

function create(text: string) {
	const value = parseFileType(text)
	if (!value) {
		invalid.value = text.trim()
		return
	}
	search.value = ''
	if (!model.value.includes(value) && model.value.length < props.max) model.value = [...model.value, value]
}
</script>
