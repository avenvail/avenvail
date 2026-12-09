<template>
	<p v-if="match" class="text-meta text-muted truncate" :title="title" data-testid="search-snippet" :data-kind="match.kind" :data-from="match.from ?? undefined">
		<UIcon :name="icon(match)" class="size-3 align-[-1px] me-0.5" aria-hidden="true" />
		<span class="sr-only">{{ label(match) }}: </span>
		<span class="text-dimmed" aria-hidden="true">{{ source(match) }}: </span>
		<template v-for="(part, i) in match.parts" :key="i">
			<mark v-if="part.hit" class="bg-transparent text-highlighted font-medium">{{ part.text }}</mark>
			<template v-else>
				{{ part.text }}
			</template>
		</template>
		<span v-if="shown.length > 1" class="sr-only">{{ shown.slice(1).map(m => label(m)).join(', ') }}</span>
	</p>
</template>

<script setup lang="ts">
const props = defineProps<{ matches: SearchMatch[] }>()
const { t, te } = useI18n()

const shown = computed(() => props.matches.filter(m => m.kind !== 'name'))
const match = computed(() => shown.value[0])

function source(m: SearchMatch) {
	return m.page ? t('files.matchPage', { name: m.sourceName ?? '', page: m.page }) : m.sourceName
}

function label(m: SearchMatch) {
	const name = source(m) ?? ''
	if (m.kind === 'tag') return t('files.matchTag', { name })
	if (m.kind === 'field') return t('files.matchField', { name })
	const key = m.from ? `automationNodes.${m.from}.name` : null
	const step = key && te(key, 'en') ? t(key) : m.fromName ?? null
	return step ? t('files.matchFrom', { name, step }) : t('files.matchIn', { name })
}

function icon(m: SearchMatch) {
	if (m.kind === 'tag') return 'i-lucide-tag'
	if (m.kind === 'field') return 'i-lucide-text-cursor-input'
	return m.fromIcon ?? 'i-lucide-paperclip'
}

const title = computed(() => shown.value.map(m => `${label(m)}: ${m.parts.map(p => p.text).join('')}`).join('\n'))
</script>
