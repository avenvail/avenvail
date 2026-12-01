<script setup lang="ts">
import type { ContentNavigationItem } from '@nuxt/content'

const navigation = inject<Ref<ContentNavigationItem[] | undefined>>('navigation')
const { repository } = useAppConfig()
</script>

<template>
  <UHeader :ui="{ center: 'flex-1' }" to="/" title="Tessra docs">
    <template #title>
      <AppLogo />
    </template>

    <UContentSearchButton :collapsed="false" class="w-full" />

    <template #right>
      <UContentSearchButton class="lg:hidden" />
      <UColorModeButton />
      <UButton :to="repository" target="_blank" icon="i-simple-icons-github" color="neutral" variant="ghost" aria-label="GitHub" />
    </template>

    <template #body>
      <UContentNavigation highlight :navigation="navigation" />
    </template>
  </UHeader>
</template>
