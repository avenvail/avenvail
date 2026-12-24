<template>
	<time v-if="value" :datetime="value" :title="formatDateDetail(value)">{{ formats[format](value) }}</time>
	<span v-else>{{ t('common.never') }}</span>
</template>

<script setup lang="ts">
const props = withDefaults(defineProps<{ value: string | null, format?: 'full' | 'date' | 'day' | 'relative' }>(), { format: 'full' })

const { t } = useI18n()
const now = props.format === 'relative' ? useNow() : undefined
const formats = { full: formatDate, date: formatDateOnly, day: formatDay, relative: (value: string) => formatRelative(value, now?.value) }
</script>
