<template>
	<aside class="my-8 max-w-(--docs-prose-width) rounded-md border border-default bg-elevated/50 px-5 py-4" aria-label="Next step">
		<div class="text-default text-pretty">
			<slot mdc-unwrap="p" />
		</div>
		<div class="mt-4 flex flex-wrap items-center gap-2">
			<UButton :to="props.to" :label="props.label" trailing-icon="i-lucide-arrow-right" />
			<UButton v-if="secondaryExternal" :to="secondaryTo" :label="secondaryLabel" :icon="secondaryIcon" target="_blank" rel="noopener noreferrer" color="neutral" variant="outline" />
			<UButton v-else :to="secondaryTo" :label="secondaryLabel" color="neutral" variant="outline" />
		</div>
	</aside>
</template>

<script setup lang="ts">
const props = defineProps<{ to: string, label: string, secondaryTo?: string, secondaryLabel?: string }>()

const secondaryTo = computed(() => props.secondaryTo ?? 'https://github.com/avenvail/avenvail')
const secondaryLabel = computed(() => props.secondaryLabel ?? 'View on GitHub')
const secondaryExternal = computed(() => /^https?:/.test(secondaryTo.value))
const secondaryIcon = computed(() => secondaryTo.value.startsWith('https://github.com/') ? 'i-simple-icons-github' : undefined)
</script>
