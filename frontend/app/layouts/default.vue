<script setup lang="ts">
import type { NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const open = ref(false)
const { designSystem } = useRuntimeConfig().public
const route = useRoute()
const docs = useDocs()
const quarantine = useQuarantineCount()
useLiveSharedState()
const inAutomations = computed(() => route.path === '/automations' || route.path.startsWith('/automations/'))
const expanded = ref<string[]>(inAutomations.value ? ['automations'] : [])
watch(inAutomations, (value) => {
  expanded.value = value ? [...new Set([...expanded.value, 'automations'])] : expanded.value.filter(v => v !== 'automations')
})
watch(expanded, (now, before) => {
  if (now.includes('automations') && !before.includes('automations') && !inAutomations.value) navigateTo('/automations')
})
onMounted(() => { quarantine.refresh() })
watch(() => route.path, () => { if (inAutomations.value) quarantine.refresh() })

const automationSection = computed(() => {
  const path = route.path
  if (path.startsWith('/automations/connections')) return 'connections'
  if (path === '/automations/quarantine') return 'quarantine'
  return inAutomations.value ? 'workflows' : null
})

function items(collapsed: boolean): NavigationMenuItem[] {
  const close = () => { open.value = false }
  const section = automationSection.value
  return [
    { label: t('nav.files'), icon: 'i-lucide-files', to: '/', active: route.path === '/', onSelect: close },
    { label: t('nav.shares'), icon: 'i-lucide-link', to: '/shares', onSelect: close },
    {
      label: t('nav.automations'),
      icon: 'i-lucide-workflow',
      value: 'automations',
      active: collapsed && !!section,
      children: [
        { label: t('nav.workflows'), to: '/automations', active: section === 'workflows', onSelect: close },
        { label: t('nav.connections'), to: '/automations/connections', active: section === 'connections', onSelect: close },
        {
          label: t('nav.quarantine'),
          to: '/automations/quarantine',
          active: section === 'quarantine',
          badge: quarantine.count.value ? { label: String(quarantine.count.value), color: 'warning' as const, variant: 'subtle' as const } : undefined,
          onSelect: close,
        },
      ],
    },
    { label: t('nav.trash'), icon: 'i-lucide-trash-2', to: '/trash', onSelect: close },
    { label: t('nav.settings'), icon: 'i-lucide-settings', to: '/settings', active: route.path.startsWith('/settings'), onSelect: close },
    ...(designSystem ? [{ label: t('nav.designSystem'), icon: 'i-lucide-palette', to: '/design-system', onSelect: close }] : []),
  ]
}
const helpItems = computed<NavigationMenuItem[]>(() => [
  { label: t('nav.docs'), icon: 'i-lucide-book-open', to: docs(), target: '_blank' },
])
</script>

<template>
  <UDashboardGroup storage="local" storage-key="avenvail.dashboard" unit="rem">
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
        <UNavigationMenu
          v-model="expanded"
          :collapsed="collapsed"
          :items="items(collapsed)"
          orientation="vertical"
          type="multiple"
          tooltip
          popover
          :ui="{ childList: 'ms-[1.625rem] border-s-0', childItem: 'ps-0 ms-0' }"
          :aria-label="t('nav.main')"
          data-testid="nav-main"
        />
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
