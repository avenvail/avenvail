<script setup lang="ts">
const { data: navigation } = await useAsyncData('navigation', () => queryCollectionNavigation('docs'))
const { data: files } = useLazyAsyncData('search', () => queryCollectionSearchSections('docs'), { server: false })

useSeoMeta({ titleTemplate: title => title ? `${title} - Avenvail docs` : 'Avenvail docs' })

provide('navigation', navigation)

const route = useRoute()
const searchShortcut = computed(() => route.path.replace(/\/$/, '') === '/api' ? '' : 'meta_k')
</script>

<template>
  <UApp>
    <NuxtLoadingIndicator />
    <a href="#content" class="sr-only focus:not-sr-only focus:fixed focus:top-3 focus:start-3 focus:z-[60] focus:rounded-md focus:bg-default focus:px-3 focus:py-2 focus:text-sm focus:font-medium focus:text-highlighted focus:ring-2 focus:ring-primary">
      Skip to content
    </a>
    <AppHeader />
    <NuxtLayout>
      <NuxtPage />
    </NuxtLayout>
    <ClientOnly>
      <LazyUContentSearch :key="searchShortcut" :files="files" :navigation="navigation" :shortcut="searchShortcut" placeholder="Search documentation" />
    </ClientOnly>
  </UApp>
</template>
