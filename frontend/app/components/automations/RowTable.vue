<template>
	<div v-if="rows.length" role="table" :aria-label="label" :aria-rowcount="rows.length + 1">
		<div role="row" :class="['grid gap-3 pb-1.5 border-b border-default text-xs font-medium text-muted', headerClass]">
			<span v-for="header in headers" :key="header" role="columnheader">{{ header }}</span>
			<span role="columnheader" class="sr-only">{{ t('automations.ai.categories.actions') }}</span>
		</div>
		<div
			v-for="(row, index) in rows"
			:key="index"
			role="row"
			:class="['grid gap-x-3 gap-y-1.5 py-2 border-b border-default', rowClass]"
			:data-testid="`${rowTestid}-${index}`"
		>
			<slot :row="row" :index="index" />
		</div>
	</div>
	<p v-else class="text-sm text-muted">
		{{ empty }}
	</p>
</template>

<script setup lang="ts" generic="T">
defineProps<{
	rows: T[]
	label: string
	headers: string[]
	/** Grid columns for the header row, which also sets the breakpoint it shows from. */
	headerClass: string
	rowClass: string
	rowTestid: string
	empty: string
}>()
defineSlots<{ default: (props: { row: T, index: number }) => unknown }>()
const { t } = useI18n()
</script>
