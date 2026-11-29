<script setup lang="ts">
import type { NavigationMenuItem, TreeItem } from '@nuxt/ui'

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

type FolderNode = TreeItem & { value: string, children?: FolderNode[] }

function folderNodes(parentId: string | null): FolderNode[] {
  return children(parentId).map((f) => {
    const nested = folderNodes(f.id)
    return { value: f.id, label: f.name, icon: nested.length ? undefined : 'i-lucide-folder', children: nested.length ? nested : undefined }
  })
}

const folderTree = computed(() => folderNodes(null))
const currentFolderId = computed(() => route.path === '/' && typeof route.query.folder === 'string' ? route.query.folder : null)

function findNode(nodes: FolderNode[], id: string): FolderNode | undefined {
  for (const node of nodes) {
    if (node.value === id) return node
    const found = node.children && findNode(node.children, id)
    if (found) return found
  }
}

const selectedFolder = computed(() => currentFolderId.value ? findNode(folderTree.value, currentFolderId.value) : undefined)
const expandedFolders = ref<string[]>([])
watch([currentFolderId, folders], () => {
  const opened = path(currentFolderId.value).map(f => f.id)
  expandedFolders.value = [...new Set([...expandedFolders.value, ...opened])]
}, { immediate: true })

function openFolder(e: { preventDefault: () => void }, item: FolderNode) {
  e.preventDefault()
  open.value = false
  navigateTo({ path: '/', query: { folder: item.value } })
}

const drag = useDragMove()
const treeDropTarget = ref<string | null>(null)
let expandTimer: ReturnType<typeof setTimeout> | undefined

function onTreeDragOver(e: DragEvent, item: FolderNode, expanded: boolean) {
  if (!drag.over(e, item.value)) return
  if (treeDropTarget.value !== item.value) {
    treeDropTarget.value = item.value
    clearTimeout(expandTimer)
    if (item.children?.length && !expanded) {
      expandTimer = setTimeout(() => { expandedFolders.value = [...expandedFolders.value, item.value] }, 700)
    }
  }
}

function onTreeDragLeave(item: FolderNode) {
  if (treeDropTarget.value === item.value) {
    treeDropTarget.value = null
    clearTimeout(expandTimer)
  }
}

function onTreeDrop(e: DragEvent, destination: string | null) {
  treeDropTarget.value = null
  clearTimeout(expandTimer)
  drag.drop(e, destination)
}

function rootFolderItems(): NavigationMenuItem[] {
  return children(null).map(f => ({
    value: f.id,
    label: f.name,
    icon: 'i-lucide-folder',
    to: { path: '/', query: { folder: f.id } },
    active: currentFolderId.value === f.id,
    onSelect: () => { open.value = false },
  }))
}

const navItems = (collapsed: boolean): NavigationMenuItem[] => [
  { label: t('nav.files'), icon: 'i-lucide-files', to: '/', slot: 'files' as const, active: route.path === '/' && !route.query.folder, onSelect: () => { open.value = false } },
  {
    value: 'folders',
    label: t('nav.folders'),
    icon: 'i-lucide-folder-tree',
    type: 'trigger',
    defaultOpen: true,
    children: [
      ...(collapsed
        ? rootFolderItems()
        : folders.value.length || !foldersLoaded.value
          ? [{ value: 'folders-tree', type: 'label' as const, slot: 'folders-tree' as const, label: t('nav.folders'), class: 'p-0 font-normal' }]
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
          <template #files-label>
            <span
              class="block w-full truncate"
              :class="{ 'text-primary': treeDropTarget === 'root' }"
              @dragover="drag.over($event, null) && (treeDropTarget = 'root')"
              @dragleave="treeDropTarget = null"
              @drop.prevent.stop="onTreeDrop($event, null)"
            >{{ t('nav.files') }}</span>
          </template>
          <template #folders-tree>
            <UTree
              v-model:expanded="expandedFolders"
              :model-value="selectedFolder"
              :items="folderTree"
              :get-key="(item: FolderNode) => item.value"
              :aria-label="t('nav.folders')"
              class="w-full"
              data-testid="folder-tree"
              @select="openFolder"
            >
              <template #item-wrapper="{ item, expanded, selected, ui }">
                <button
                  type="button"
                  draggable="true"
                  data-slot="link"
                  :class="[ui.link({ selected }), treeDropTarget === item.value && 'ring-1 ring-inset ring-primary bg-elevated']"
                  @dragstart="drag.startFolder($event, item.value)"
                  @dragend="drag.end()"
                  @dragover="onTreeDragOver($event, item, expanded)"
                  @dragleave="onTreeDragLeave(item)"
                  @drop.prevent.stop="onTreeDrop($event, item.value)"
                >
                  <UIcon :name="item.icon ?? (expanded ? 'i-lucide-folder-open' : 'i-lucide-folder')" data-slot="linkLeadingIcon" :class="ui.linkLeadingIcon()" />
                  <span data-slot="linkLabel" :class="ui.linkLabel()">{{ item.label }}</span>
                  <span v-if="item.children?.length" data-slot="linkTrailing" :class="ui.linkTrailing()">
                    <UIcon name="i-lucide-chevron-down" data-slot="linkTrailingIcon" :class="ui.linkTrailingIcon()" />
                  </span>
                </button>
              </template>
            </UTree>
          </template>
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
