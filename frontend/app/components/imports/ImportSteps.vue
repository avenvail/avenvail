<script setup lang="ts">
const props = defineProps<{ step: 'source' | 'configure' | 'preview' | 'import' }>()
const { t } = useI18n()

const items = computed(() => [
  { value: 'source', title: t('imports.steps.source'), icon: 'i-lucide-list' },
  { value: 'configure', title: t('imports.steps.configure'), icon: 'i-lucide-sliders-horizontal' },
  { value: 'preview', title: t('imports.steps.preview'), icon: 'i-lucide-scan-search' },
  { value: 'import', title: t('imports.steps.import'), icon: 'i-lucide-import' },
])
</script>

<template>
  <UStepper :model-value="props.step" :items="items" size="sm" disabled class="w-full" :ui="{ trigger: 'cursor-default' }" data-testid="import-steps" />
</template>
