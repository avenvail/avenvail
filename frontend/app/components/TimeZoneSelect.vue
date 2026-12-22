<template>
	<USelectMenu
		v-model="selected"
		:items="options"
		value-key="value"
		:filter-fields="['label', 'search']"
		:search-input="{ placeholder: t('timeZones.search') }"
		:ui="{ content: 'min-w-[min(26rem,calc(100vw-2rem))]', value: 'whitespace-normal text-start break-words', itemLabel: 'whitespace-normal break-words' }"
		:disabled="disabled"
		:loading="!items.length && !failed"
		:placeholder="modelValue ? label(modelValue) : t('timeZones.choose')"
		class="w-full"
		virtualize
		v-bind="$attrs"
	/>
	<UButton v-if="failed" variant="link" color="error" size="sm" icon="i-lucide-refresh-cw" @click="load">
		{{ t('timeZones.retry') }}
	</UButton>
</template>

<script setup lang="ts">
defineOptions({ inheritAttrs: false })
const props = withDefaults(defineProps<{
	/** Undefined requests an initial suggestion. Null explicitly selects inheritance. */
	modelValue: string | null | undefined
	inherit?: 'server' | 'account' | 'workflow'
	inheritZone?: string
	disabled?: boolean
}>(), { inherit: 'server' })
const emit = defineEmits<{ 'update:modelValue': [value: string | null] }>()
const { t } = useI18n()
const { serverZone, accountZone, items, detected, label, load, failed } = useTimeZones()
watch(items, (zones) => {
	if (zones.length && props.modelValue === undefined) emit('update:modelValue', detected.value)
}, { immediate: true })
const selected = computed({
	get: () => props.modelValue === null ? 'inherit' : props.modelValue,
	set: (value) => {
		if (value) emit('update:modelValue', value === 'inherit' ? null : value)
	},
})
const options = computed(() => {
	// Searching for “UTC” matches every offset. Keep UTC and the detected zone easy to reach.
	const priority = (id: string) => id === 'UTC' ? 0 : id === detected.value ? 1 : 2
	const sorted = [...items.value].sort((a, b) => priority(a.id) - priority(b.id))
	const zone = props.inheritZone || (props.inherit === 'server' ? serverZone.value : accountZone.value)
	const inheritLabel = props.inherit === 'server' && !items.value.length
		? t('timeZones.useServer')
		: t(`timeZones.${props.inherit}`, { zone })
	return [
		{ value: 'inherit', label: inheritLabel, search: '' },
		...sorted.map(({ id, offsetMinutes }) => ({
			value: id,
			label: detected.value === id ? t('timeZones.detected', { zone: label(id) }) : label(id),
			search: `${id.replaceAll('_', ' ')} ${utcOffsetLabel(offsetMinutes).replace('\u2212', '-')}`,
		})),
	]
})
</script>
