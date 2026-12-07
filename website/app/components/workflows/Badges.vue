<template>
	<ul class="flex flex-wrap gap-2" aria-label="Trigger and requirements">
		<li class="inline-flex items-center gap-1.5 rounded-md px-2.5 py-1 font-medium" :class="[size, page.ai === 'none' ? 'bg-elevated text-highlighted' : 'bg-primary/10 text-primary']">
			<UIcon :name="page.ai === 'none' ? 'i-lucide-cpu' : 'i-lucide-sparkles'" class="size-4" />
			{{ aiLabels[page.ai] }}
		</li>
		<li class="inline-flex items-center gap-1.5 rounded-md border border-default px-2.5 py-1 text-toned" :class="size">
			<UIcon :name="triggerIcons[page.trigger.type] ?? 'i-lucide-zap'" class="size-4" />
			{{ page.trigger.name }}
		</li>
		<li v-for="c in page.connections" :key="c.key" class="inline-flex items-center gap-1.5 rounded-md border border-default px-2.5 py-1 text-toned" :class="size">
			<UIcon :name="integrations[c.integration]?.icon ?? 'i-lucide-plug'" class="size-4" />
			{{ c.requirement }}<span v-if="!c.required" class="text-muted">(optional)</span>
		</li>
	</ul>
</template>

<script setup lang="ts">
import type { WorkflowPage } from '../../../workflows/library'
import { aiLabels, integrations, triggerIcons } from '../../../workflows/labels'

const props = defineProps<{ page: Pick<WorkflowPage, 'trigger' | 'connections' | 'ai'>, small?: boolean }>()
const size = computed(() => props.small ? 'text-xs' : 'text-sm')
</script>
