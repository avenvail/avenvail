<template>
	<time v-if="value" :datetime="value" :title="formatDateDetail(value)">{{ formats[format](value) }}</time>
	<span v-else>{{ t('common.never') }}</span>
</template>

<script setup lang="ts">
withDefaults(defineProps<{ value: string | null, format?: 'full' | 'date' | 'day' | 'relative' }>(), { format: 'full' })

const { t } = useI18n()
const formats = { full: formatDate, date: formatDateOnly, day: formatDay, relative: formatRelative }
</script>
