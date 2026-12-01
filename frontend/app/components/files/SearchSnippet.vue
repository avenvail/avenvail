<script setup lang="ts">
defineProps<{ match: SearchSnippet }>()
const { t } = useI18n()
</script>

<template>
  <p class="text-meta text-muted truncate" :title="match.parts.map(p => p.text).join('')" data-testid="search-snippet">
    <UIcon name="i-lucide-paperclip" class="size-3 align-[-1px] me-0.5" :aria-label="t('files.matchIn', { name: match.attachmentName })" />
    <template v-for="(part, i) in match.parts" :key="i">
      <mark v-if="part.hit" class="bg-transparent text-highlighted font-medium">{{ part.text }}</mark>
      <template v-else>{{ part.text }}</template>
    </template>
  </p>
</template>
