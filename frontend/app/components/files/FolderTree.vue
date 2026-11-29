<script setup lang="ts">
import type { ContextMenuItem, TreeItem } from '@nuxt/ui'

const props = defineProps<{ menu: (folder: Folder) => ContextMenuItem[][], hideable?: boolean }>()
const emit = defineEmits<{ navigate: [], create: [parentId: string | null], hide: [] }>()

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

function onToggle(e: CustomEvent<{ originalEvent: Event }>, item: FolderNode) {
  if (e.detail?.originalEvent?.type === 'click' && expanded.value.includes(item.value)) e.preventDefault()
}

const contextFolder = ref<Folder | null>(null)
const contextItems = computed(() => contextFolder.value
  ? props.menu(contextFolder.value)
  : [[{ label: t('folders.new'), icon: 'i-lucide-folder-plus', onSelect: () => emit('create', null) }]])

function onContextMenu(e: MouseEvent) {
  const id = (e.target as Element | null)?.closest('[data-folder-id]')?.getAttribute('data-folder-id')
  contextFolder.value = id ? byId.value.get(id) ?? null : null
}

function onContextOpen(open: boolean) {
  if (!open) contextFolder.value = null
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

const row = 'relative w-full h-7 flex items-center gap-1.5 ps-2 pe-1 text-[13px] rounded-sm select-none text-start cursor-default outline-none focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary'
const rowSelected = 'bg-accented text-highlighted font-medium'
const rowIdle = 'text-default font-normal hover:bg-elevated'
const rowDrop = 'bg-primary/10 ring-1 ring-inset ring-primary'
</script>

<template>
  <div class="flex flex-col h-full min-h-0" data-testid="folder-tree-panel">
    <div class="flex items-center gap-1 h-9 ps-3 pe-1.5 shrink-0">
      <h2 class="flex-1 text-xs font-medium text-muted">
        {{ t('nav.folders') }}
      </h2>
      <UTooltip :text="t('folders.createTopLevel')">
        <UButton icon="i-lucide-folder-plus" size="xs" color="neutral" variant="ghost" :aria-label="t('folders.createTopLevel')" @click="emit('create', null)" />
      </UTooltip>
      <UTooltip v-if="hideable" :text="t('folders.hideTree')">
        <UButton icon="i-lucide-panel-left-close" size="xs" color="neutral" variant="ghost" :aria-label="t('folders.hideTree')" @click="emit('hide')" />
      </UTooltip>
    </div>

    <UContextMenu :items="contextItems" class="flex-1 min-h-0" @update:open="onContextOpen">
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
          <UIcon name="i-lucide-files" class="size-4 shrink-0" :class="atRoot ? 'text-default' : 'text-muted'" />
          <span class="truncate">{{ t('folders.allFiles') }}</span>
        </button>

        <UTree
          v-if="tree.length"
          v-model:expanded="expanded"
          :model-value="selected"
          :items="tree"
          :get-key="(item: FolderNode) => item.value"
          :aria-label="t('nav.folders')"
          :ui="{ listWithChildren: 'ms-[13px] border-s border-default', itemWithChildren: 'ps-[3px] -ms-px' }"
          class="w-full"
          data-testid="folder-tree"
          @select="onSelect"
          @toggle="onToggle"
        >
          <template #item-wrapper="{ item, expanded: isExpanded, selected: isSelected, handleToggle }">
            <div
              draggable="true"
              :data-folder-id="item.value"
              :data-menu="contextFolder?.id === item.value ? 'open' : undefined"
              :class="[row, 'group', isSelected ? rowSelected : rowIdle, dropTarget === item.value && rowDrop]"
              @dragstart="drag.startFolder($event, item.value)"
              @dragend="drag.end()"
              @dragover="onDragOver($event, item.value, item, isExpanded)"
              @dragleave="onDragLeave(item.value)"
              @drop.prevent.stop="onDrop($event, item.value)"
            >
              <span class="grid place-items-center size-3 shrink-0" data-folder-toggle @click.stop="item.children?.length && handleToggle()">
                <UIcon
                  v-if="item.children?.length" name="i-lucide-chevron-right"
                  class="size-3 text-dimmed transition-transform motion-reduce:transition-none" :class="{ 'rotate-90': isExpanded }"
                />
              </span>
              <UIcon :name="isExpanded && item.children?.length ? 'i-lucide-folder-open' : 'i-lucide-folder'" class="size-4 shrink-0" :class="isSelected ? 'text-default' : 'text-muted'" />
              <span class="flex-1 truncate">{{ item.label }}</span>
              <UDropdownMenu v-if="byId.get(item.value)" :items="menu(byId.get(item.value)!)" :content="{ align: 'start' }">
                <UButton
                  icon="i-lucide-ellipsis" size="xs" color="neutral" variant="ghost" tabindex="-1"
                  class="size-5 p-0 justify-center shrink-0 pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-visible:opacity-100 pointer-fine:data-[state=open]:opacity-100 pointer-fine:group-data-[menu=open]:opacity-100"
                  :aria-label="t('folders.actionsFor', { name: item.label })"
                  @click.stop @keydown.stop
                />
              </UDropdownMenu>
            </div>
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
