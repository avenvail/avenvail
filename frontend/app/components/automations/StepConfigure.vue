<script setup lang="ts">
const open = defineModel<boolean>('open', { default: false })
const props = defineProps<{ title: string }>()
const { t } = useI18n()
</script>

<template>
  <UModal
    v-model:open="open"
    :title="props.title"
    :description="t('automations.configure.description')"
    :ui="{ content: 'sm:max-w-[min(1000px,calc(100vw-2rem))] h-[min(720px,calc(100dvh-2rem))] flex flex-col overflow-hidden' }"
  >
    <template #content>
      <slot />
    </template>
  </UModal>
</template>
