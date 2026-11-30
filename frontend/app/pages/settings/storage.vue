<script setup lang="ts">
definePageMeta({ admin: true })

const { t } = useI18n()
const { data: info } = await useAsyncData('instance', () => api<InstanceInfo>('/api/v1/instance'))
</script>

<template>
  <section class="space-y-4">
    <AppSectionHeader :title="t('storage.title')" :description="t('storage.intro')" />
    <StorageCheck :info="info ?? null" />
  </section>
</template>
