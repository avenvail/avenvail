<script setup lang="ts">
const props = defineProps<{ path: string, label?: string }>()
const { t } = useI18n()
const docs = useDocs()
</script>

<template>
  <UButton
    :to="docs(props.path)"
    target="_blank"
    :label="props.label ?? t('docs.learnMore')"
    trailing-icon="i-lucide-arrow-up-right"
    variant="link"
    size="sm"
    class="p-0"
    data-testid="docs-link"
  />
</template>
