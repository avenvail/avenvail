<template>
	<ul class="flex flex-wrap gap-1.5" aria-label="Details">
		<li class="inline-flex items-center gap-1.5 rounded-md border border-default px-2 py-0.5 text-xs text-toned">
			<UIcon :name="triggerIcons[page.trigger.type] ?? 'i-lucide-zap'" class="size-3.5" />
			{{ page.trigger.name }}
		</li>
		<li v-for="id in page.integrations.filter(i => i !== 'ai')" :key="id" class="inline-flex items-center gap-1.5 rounded-md border border-default px-2 py-0.5 text-xs text-toned">
			<UIcon :name="integrations[id]?.icon ?? 'i-lucide-plug'" class="size-3.5" />
			{{ integrationLabel(id) }}
		</li>
		<li class="inline-flex items-center gap-1.5 rounded-md border px-2 py-0.5 text-xs" :class="page.ai === 'none' ? 'border-default text-toned' : 'border-(--ui-border-accented) text-highlighted'">
			<UIcon :name="page.ai === 'none' ? 'i-lucide-cpu' : 'i-lucide-sparkles'" class="size-3.5" />
			{{ aiLabels[page.ai] }}
		</li>
	</ul>
</template>

<script setup lang="ts">
import type { WorkflowPage } from '../../../workflows/library'
import { aiLabels, integrationLabel, integrations, triggerIcons } from '../../../workflows/labels'

defineProps<{ page: Pick<WorkflowPage, 'trigger' | 'integrations' | 'ai'> }>()
</script>
