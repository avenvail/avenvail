<script setup lang="ts">
const props = defineProps<{ match: SearchSnippet }>()
const { t, te } = useI18n()

const step = computed(() => {
  const from = props.match.from
  if (!from) return null
  const key = `automationNodes.${from}.name`
  return te(key, 'en') ? t(key) : props.match.fromName ?? null
})
const label = computed(() => step.value
  ? t('files.matchFrom', { name: props.match.attachmentName, step: step.value })
  : t('files.matchIn', { name: props.match.attachmentName }))
</script>

<template>
  <p class="text-meta text-muted truncate" :title="`${label}: ${match.parts.map(p => p.text).join('')}`" data-testid="search-snippet" :data-from="match.from ?? undefined">
    <UIcon :name="match.fromIcon ?? 'i-lucide-paperclip'" class="size-3 align-[-1px] me-0.5" aria-hidden="true" />
    <span class="sr-only">{{ label }}: </span>
    <span class="text-dimmed" aria-hidden="true">{{ match.attachmentName }}: </span>
    <template v-for="(part, i) in match.parts" :key="i">
      <mark v-if="part.hit" class="bg-transparent text-highlighted font-medium">{{ part.text }}</mark>
      <template v-else>{{ part.text }}</template>
    </template>
  </p>
</template>
