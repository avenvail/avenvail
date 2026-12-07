<template>
	<ul class="flex flex-wrap gap-2" aria-label="Trigger and requirements">
		<li class="inline-flex items-center gap-1.5 rounded-md border border-default px-2.5 py-1 text-toned" :class="size">
			<UIcon :name="triggerIcons[page.trigger.type] ?? 'i-lucide-zap'" class="size-4" />
			{{ page.trigger.name }}
		</li>
		<li v-for="c in page.connections" :key="c.key" class="inline-flex items-center gap-1.5 rounded-md border px-2.5 py-1" :class="[size, c.integration === 'ai' ? 'border-(--ui-border-accented) text-highlighted' : 'border-default text-toned']">
			<UIcon :name="integrations[c.integration]?.icon ?? 'i-lucide-plug'" class="size-4" />
			{{ c.requirement }}<span v-if="!c.required" class="text-muted">(optional)</span>
		</li>
		<li v-if="page.ai === 'none'" class="inline-flex items-center gap-1.5 rounded-md border border-default px-2.5 py-1 text-toned" :class="size">
			<UIcon name="i-lucide-cpu" class="size-4" />
			No AI
		</li>
	</ul>
</template>

<script setup lang="ts">
import type { WorkflowPage } from '../../../workflows/library'
import { integrations, triggerIcons } from '../../../workflows/labels'

const props = defineProps<{ page: Pick<WorkflowPage, 'trigger' | 'connections' | 'ai'>, small?: boolean }>()
const size = computed(() => props.small ? 'text-xs' : 'text-sm')
</script>
