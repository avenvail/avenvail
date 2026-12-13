<template>
	<UCollapsible v-model:open="open" class="border-t border-default" :ui="{ content: 'pb-4' }">
		<button
			type="button"
			class="group flex h-11 w-full items-center gap-2 rounded-sm text-start focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
			:data-testid="testid ? `${testid}-toggle` : undefined"
		>
			<slot name="leading" />
			<span class="flex-1 min-w-0 truncate text-sm font-medium text-highlighted">{{ title }}</span>
			<span v-if="summary !== undefined" class="shrink-0 text-sm text-muted tabular-nums group-hover:text-default" :data-testid="testid ? `${testid}-summary` : undefined">{{ summary }}</span>
			<UIcon name="i-lucide-chevron-right" class="size-4 shrink-0 text-dimmed transition-transform group-hover:text-muted group-data-[state=open]:rotate-90 motion-reduce:transition-none" />
		</button>
		<template #content>
			<slot />
		</template>
	</UCollapsible>
</template>

<script setup lang="ts">
defineProps<{ title: string, summary?: string | number, testid?: string }>()
const open = defineModel<boolean>('open', { default: false })
</script>
