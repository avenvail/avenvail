<script setup lang="ts">
const { repository } = useAppConfig()
const route = useRoute()
const searchKbds = computed(() => route.path.replace(/\/$/, '') === '/api' ? [] : ['meta', 'k'])
</script>

<template>
  <UHeader
    to="/"
    title="Avenvail docs"
    mode="slideover"
    :menu="{ side: 'left' }"
    :ui="{
      root: 'bg-default/90',
      container: 'max-w-none px-0 lg:px-0 sm:px-0 lg:grid lg:grid-cols-[var(--docs-nav-width)_minmax(0,1fr)_var(--docs-toc-width)] gap-0',
      left: 'px-4 sm:px-6 lg:px-4 xl:px-6',
      center: 'lg:justify-center lg:px-8',
      right: 'px-4 sm:px-6 lg:px-4 xl:px-6',
      body: 'p-4 sm:p-6',
    }"
  >
    <template #title>
      <AppLogo />
    </template>

    <UContentSearchButton
      :collapsed="false"
      label="Search documentation"
      :kbds="searchKbds"
      variant="outline"
      class="w-full max-w-[25rem] min-w-[20rem]"
    />

    <template #right>
      <UButton to="/api" label="API" icon="i-lucide-braces" color="neutral" variant="ghost" class="hidden sm:inline-flex" />
      <UContentSearchButton class="lg:hidden" />
      <UColorModeButton />
      <UButton :to="repository" target="_blank" icon="i-simple-icons-github" color="neutral" variant="ghost" aria-label="Avenvail on GitHub" />
    </template>

    <template #body>
      <DocsNavigation />
    </template>
  </UHeader>
</template>
