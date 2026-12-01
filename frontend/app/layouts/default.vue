<script setup lang="ts">
import type { NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const open = ref(false)
const { designSystem } = useRuntimeConfig().public
const route = useRoute()
const docs = useDocs()
const items = computed<NavigationMenuItem[]>(() => [
  { label: t('nav.files'), icon: 'i-lucide-files', to: '/', active: route.path === '/', onSelect: () => { open.value = false } },
  { label: t('nav.shares'), icon: 'i-lucide-link', to: '/shares', onSelect: () => { open.value = false } },
  { label: t('nav.automations'), icon: 'i-lucide-workflow', to: '/automations', active: route.path.startsWith('/automations'), onSelect: () => { open.value = false } },
  { label: t('nav.trash'), icon: 'i-lucide-trash-2', to: '/trash', onSelect: () => { open.value = false } },
  { label: t('nav.settings'), icon: 'i-lucide-settings', to: '/settings', active: route.path.startsWith('/settings'), onSelect: () => { open.value = false } },
  ...(designSystem ? [{ label: t('nav.designSystem'), icon: 'i-lucide-palette', to: '/design-system', onSelect: () => { open.value = false } }] : []),
])
const helpItems = computed<NavigationMenuItem[]>(() => [
  { label: t('nav.docs'), icon: 'i-lucide-book-open', to: docs(), target: '_blank' },
])
</script>

<template>
  <UDashboardGroup storage="local" storage-key="tessra.dashboard" unit="rem">
    <UDashboardSidebar
      id="main"
      v-model:open="open"
      collapsible
      resizable
      :min-size="12"
      :default-size="14"
      :max-size="16"
      class="bg-muted"
      :ui="{ footer: 'lg:border-t lg:border-default' }"
    >
      <template #header="{ collapsed }">
        <NuxtLink to="/" class="flex rounded-md" :class="{ 'mx-auto': collapsed }" :aria-label="t('nav.home')">
          <AppLogo :wordmark="!collapsed" />
        </NuxtLink>
      </template>

      <template #default="{ collapsed }">
        <UDashboardSearchButton :collapsed="collapsed" :label="t('search.button')" class="bg-transparent ring-default" />
        <UNavigationMenu :collapsed="collapsed" :items="items" orientation="vertical" tooltip popover :aria-label="t('nav.main')" />
        <UNavigationMenu :collapsed="collapsed" :items="helpItems" orientation="vertical" tooltip :aria-label="t('nav.help')" class="mt-auto" data-testid="nav-docs" />
      </template>

      <template #footer="{ collapsed }">
        <UserMenu :collapsed="collapsed" />
      </template>
    </UDashboardSidebar>

    <AppSearch />

    <slot />
  </UDashboardGroup>
</template>
