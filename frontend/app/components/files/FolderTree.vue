<script setup lang="ts">
import type { ContextMenuItem, TreeItem } from '@nuxt/ui'

const props = defineProps<{ menu: (folder: Folder) => ContextMenuItem[][] }>()
const emit = defineEmits<{ navigate: [], create: [parentId: string | null] }>()

const { t } = useI18n()
const route = useRoute()
const { folders, loaded, byId, children, path } = useFolders()
const drag = useDragMove()

type FolderNode = TreeItem & { value: string, children?: FolderNode[] }

function nodes(parentId: string | null): FolderNode[] {
  return children(parentId).map((f) => {
    const nested = nodes(f.id)
    return { value: f.id, label: f.name, children: nested.length ? nested : undefined }
  })
}

const tree = computed(() => nodes(null))
const currentId = computed(() => typeof route.query.folder === 'string' ? route.query.folder : null)
const atRoot = computed(() => !currentId.value)

function find(list: FolderNode[], id: string): FolderNode | undefined {
  for (const node of list) {
    if (node.value === id) return node
    const found = node.children && find(node.children, id)
    if (found) return found
  }
}

const selected = computed(() => currentId.value ? find(tree.value, currentId.value) : undefined)
const expanded = ref<string[]>([])
watch([currentId, folders], () => {
  expanded.value = [...new Set([...expanded.value, ...path(currentId.value).map(f => f.id)])]
}, { immediate: true })

function go(folder: string | null) {
  emit('navigate')
  navigateTo({ path: '/', query: folder ? { folder } : {} })
}

function onSelect(e: { preventDefault: () => void }, item: FolderNode) {
  e.preventDefault()
  go(item.value)
}

const contextFolder = ref<Folder | null>(null)
const contextItems = computed(() => contextFolder.value
  ? props.menu(contextFolder.value)
  : [[{ label: t('folders.new'), icon: 'i-lucide-folder-plus', onSelect: () => emit('create', null) }]])

function onContextMenu(e: MouseEvent) {
  const id = (e.target as Element | null)?.closest('[data-folder-id]')?.getAttribute('data-folder-id')
  contextFolder.value = id ? byId.value.get(id) ?? null : null
}

const dropTarget = ref<string | null>(null)
let expandTimer: ReturnType<typeof setTimeout> | undefined

function onDragOver(e: DragEvent, id: string | null, node?: FolderNode, isExpanded?: boolean) {
  if (!drag.over(e, id)) return
  const key = id ?? 'root'
  if (dropTarget.value === key) return
  dropTarget.value = key
  clearTimeout(expandTimer)
  if (node?.children?.length && !isExpanded) {
    expandTimer = setTimeout(() => { expanded.value = [...expanded.value, node.value] }, 700)
  }
}

function onDragLeave(id: string | null) {
  if (dropTarget.value !== (id ?? 'root')) return
  dropTarget.value = null
  clearTimeout(expandTimer)
}

function onDrop(e: DragEvent, id: string | null) {
  dropTarget.value = null
  clearTimeout(expandTimer)
  drag.drop(e, id)
}

const row = 'relative w-full h-7 flex items-center gap-1.5 px-2 text-[13px] rounded-sm select-none text-start focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary'
const rowSelected = 'bg-elevated text-highlighted font-medium shadow-[inset_2px_0_0_0_var(--ui-primary)]'
const rowIdle = 'text-default hover:bg-elevated/60'
const rowDrop = 'bg-primary/10 ring-1 ring-inset ring-primary'
</script>

<template>
  <div class="flex flex-col h-full min-h-0" data-testid="folder-tree-panel">
    <div class="flex items-center gap-1 h-9 ps-3 pe-1.5 shrink-0">
      <h2 class="flex-1 text-[11px] font-semibold uppercase tracking-wider text-muted">
        {{ t('nav.folders') }}
      </h2>
      <UTooltip :text="t('folders.new')">
        <UButton icon="i-lucide-folder-plus" size="xs" color="neutral" variant="ghost" :aria-label="t('folders.new')" @click="emit('create', currentId)" />
      </UTooltip>
    </div>

    <UContextMenu :items="contextItems" class="flex-1 min-h-0">
      <div class="flex-1 min-h-0 overflow-y-auto px-1.5 pb-2" @contextmenu="onContextMenu">
        <button
          type="button"
          :class="[row, atRoot ? rowSelected : rowIdle, dropTarget === 'root' && rowDrop]"
          :aria-current="atRoot ? 'page' : undefined"
          data-testid="folder-tree-root"
          @click="go(null)"
          @dragover="onDragOver($event, null)"
          @dragleave="onDragLeave(null)"
          @drop.prevent.stop="onDrop($event, null)"
        >
          <UIcon name="i-lucide-files" class="size-4 shrink-0 text-muted" />
          <span class="truncate">{{ t('folders.allFiles') }}</span>
        </button>

        <UTree
          v-if="tree.length"
          v-model:expanded="expanded"
          :model-value="selected"
          :items="tree"
          :get-key="(item: FolderNode) => item.value"
          :aria-label="t('nav.folders')"
          :ui="{ listWithChildren: 'ms-3.5 border-s border-default', itemWithChildren: 'ps-1 -ms-px' }"
          class="w-full"
          data-testid="folder-tree"
          @select="onSelect"
        >
          <template #item-wrapper="{ item, expanded: isExpanded, selected: isSelected }">
            <button
              type="button"
              draggable="true"
              :data-folder-id="item.value"
              :class="[row, 'group', isSelected ? rowSelected : rowIdle, dropTarget === item.value && rowDrop]"
              @dragstart="drag.startFolder($event, item.value)"
              @dragend="drag.end()"
              @dragover="onDragOver($event, item.value, item, isExpanded)"
              @dragleave="onDragLeave(item.value)"
              @drop.prevent.stop="onDrop($event, item.value)"
            >
              <UIcon
                v-if="item.children?.length" name="i-lucide-chevron-right"
                class="size-3.5 shrink-0 text-dimmed transition-transform motion-reduce:transition-none" :class="{ 'rotate-90': isExpanded }"
              />
              <span v-else class="size-3.5 shrink-0" />
              <UIcon :name="isExpanded && item.children?.length ? 'i-lucide-folder-open' : 'i-lucide-folder'" class="size-4 shrink-0" :class="isSelected ? 'text-primary' : 'text-muted'" />
              <span class="truncate">{{ item.label }}</span>
            </button>
          </template>
        </UTree>

        <p v-else-if="loaded" class="px-2 py-3 text-xs text-muted" data-testid="folders-empty">
          {{ t('folders.treeEmpty') }}
        </p>
      </div>
    </UContextMenu>

    <p v-if="folders.length" class="shrink-0 px-3 h-8 flex items-center border-t border-default text-[11px] text-muted tabular-nums">
      {{ t('folders.count', { n: folders.length }, folders.length) }}
    </p>
  </div>
</template>
