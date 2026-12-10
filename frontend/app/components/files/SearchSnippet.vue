<template>
	<component :is="as" v-if="match" class="text-meta text-muted truncate" :title="title(matches)" data-testid="search-snippet" :data-kind="match.kind" :data-from="match.from ?? undefined">
		<UIcon :name="icon(match)" class="size-3 align-[-1px] me-0.5" aria-hidden="true" />
		<span class="sr-only">{{ label(match) }}: </span>
		<span class="text-dimmed" aria-hidden="true">{{ match.sourceName }}: </span>
		<template v-for="(part, i) in match.parts" :key="i">
			<mark v-if="part.hit" class="bg-transparent text-highlighted font-medium">{{ part.text }}</mark>
			<template v-else>
				{{ part.text }}
			</template>
		</template>
		<span v-if="shown.length > 1" class="sr-only">{{ shown.slice(1).map(m => label(m)).join(', ') }}</span>
	</component>
</template>

<script setup lang="ts">
const props = withDefaults(defineProps<{ matches: SearchMatch[], as?: 'p' | 'span' }>(), { as: 'p' })
const { label, icon, title } = useMatchLabels()

const shown = computed(() => props.matches.filter(m => m.kind !== 'name'))
const match = computed(() => shown.value[0])
</script>
