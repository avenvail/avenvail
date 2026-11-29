<script setup lang="ts">
import type { NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const open = ref(false)
const { designSystem } = useRuntimeConfig().public
const settings = useSettingsNav()
const route = useRoute()
const { folders, loaded: foldersLoaded, children, path, refresh: refreshFolders, create: createFolder } = useFolders()
onMounted(() => { refreshFolders().catch(() => {}) })
const toast = useToast()

const createOpen = ref(false)
const createError = ref<string | null>(null)
const createBusy = ref(false)
watch(createOpen, () => { createError.value = null })

async function submitCreate(name: string) {
  createBusy.value = true
  createError.value = null
  try {
    const folder = await createFolder(name, null)
    toast.add({ title: t('folders.created'), description: folder.name, color: 'success', icon: 'i-lucide-check' })
    createOpen.value = false
    await navigateTo({ path: '/', query: { folder: folder.id } })
  }
  catch (e) {
    createError.value = problemMessage(e)
  }
  finally {
    createBusy.value = false
  }
}

const openPath = computed(() => new Set(path(typeof route.query.folder === 'string' ? route.query.folder : null).map(f => f.id)))
const indent = ['', 'ps-7', 'ps-11', 'ps-15', 'ps-19']

function folderItems(parentId: string | null, depth: number): NavigationMenuItem[] {
  return children(parentId).flatMap((f) => {
    const expanded = openPath.value.has(f.id)
    return [
      {
        value: f.id,
        label: f.name,
        icon: expanded && children(f.id).length ? 'i-lucide-folder-open' : 'i-lucide-folder',
        to: { path: '/', query: { folder: f.id } },
        active: route.path === '/' && route.query.folder === f.id,
        class: indent[Math.min(depth, indent.length - 1)],
        onSelect: () => { open.value = false },
      },
      ...(expanded ? folderItems(f.id, depth + 1) : []),
    ]
  })
}

const navItems = (collapsed: boolean): NavigationMenuItem[] => [
  { label: t('nav.files'), icon: 'i-lucide-files', to: '/', active: route.path === '/' && !route.query.folder, onSelect: () => { open.value = false } },
  {
    value: 'folders',
    label: t('nav.folders'),
    icon: 'i-lucide-folder-tree',
    type: 'trigger',
    defaultOpen: true,
    children: [
      ...(folders.value.length || !foldersLoaded.value || collapsed
        ? folderItems(null, 0)
        : [{ value: 'folders-empty', type: 'label' as const, slot: 'folders-empty' as const, label: t('nav.foldersEmpty') }]),
      {
        value: 'folders-create',
        label: t('nav.createFolder'),
        icon: 'i-lucide-folder-plus',
        onSelect: () => { open.value = false; createOpen.value = true },
      },
    ],
  },
  { label: t('nav.shares'), icon: 'i-lucide-link', to: '/shares', onSelect: () => { open.value = false } },
  { label: t('nav.trash'), icon: 'i-lucide-trash-2', to: '/trash', onSelect: () => { open.value = false } },
  {
    value: 'settings',
    label: t('nav.settings'),
    icon: 'i-lucide-settings',
    to: '/settings',
    type: 'trigger',
    defaultOpen: true,
    children: settings.value.flatMap(g => g.items).map(i => ({ ...i, onSelect: () => { open.value = false } })),
  },
  ...(designSystem ? [{ label: t('nav.designSystem'), icon: 'i-lucide-palette', to: '/design-system', onSelect: () => { open.value = false } }] : []),
]
</script>

<template>
  <UDashboardGroup storage="local" storage-key="tessra.dashboard" unit="rem">
    <UDashboardSidebar
      id="main"
      v-model:open="open"
      collapsible
      resizable
      :min-size="12"
      :default-size="15"
      :max-size="22"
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
        <UNavigationMenu :collapsed="collapsed" :items="navItems(collapsed)" orientation="vertical" tooltip popover :aria-label="t('nav.main')">
          <template #folders-empty>
            <div class="flex w-full items-start gap-2 rounded-md border border-dashed border-default px-2.5 py-2 text-xs font-normal text-muted" data-testid="folders-empty">
              <UIcon name="i-lucide-folder-open" class="mt-0.5 size-4 shrink-0 text-dimmed" />
              <span>{{ t('nav.foldersEmpty') }}</span>
            </div>
          </template>
        </UNavigationMenu>
      </template>

      <template #footer="{ collapsed }">
        <UserMenu :collapsed="collapsed" />
      </template>
    </UDashboardSidebar>

    <AppSearch />

    <FilesFolderNameDialog
      v-model:open="createOpen"
      :title="t('folders.newTitle')"
      :submit-label="t('folders.create')"
      :error="createError"
      :busy="createBusy"
      @submit="submitCreate"
    />

    <slot />
  </UDashboardGroup>
</template>
