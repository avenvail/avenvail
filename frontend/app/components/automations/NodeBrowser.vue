<script setup lang="ts">
const props = defineProps<{ context: PickerContext, initialQuery?: string }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem] }>()

const { t } = useI18n()
const picker = useNodePicker(() => props.context)
const query = ref('')
const category = ref<string | null>(null)
const input = useTemplateRef<{ inputRef: HTMLInputElement | null }>('input')
const trigger = computed(() => props.context.kind === 'trigger')

interface Group { id: string, label: string, entries: PickerEntry[] }

const searching = computed(() => query.value.trim().length > 0)
const results = computed(() => searching.value ? picker.search(query.value, category.value) : [])
const elsewhere = computed(() => searching.value && category.value && !results.value.length ? picker.search(query.value).length : 0)
const categoryName = computed(() => category.value ? picker.categoryLabel(category.value) : '')

const groups = computed<Group[]>(() => {
  if (searching.value) return [{ id: 'results', label: '', entries: results.value }]
  if (category.value) return [{ id: category.value, label: '', entries: picker.byCategory(category.value) }]
  const all: Group[] = []
  if (picker.recent.value.length) all.push({ id: 'recent', label: t('automations.picker.recent'), entries: picker.recent.value.slice(0, 5) })
  for (const c of picker.categories.value) all.push({ id: c.id, label: c.label, entries: picker.byCategory(c.id) })
  return all
})

const rows = computed<PickerRow[]>(() => groups.value.flatMap(g => g.entries.map(entry => ({ key: `${g.id}:${entry.node.type}`, entry }))))
const list = usePickerList(rows, (entry) => {
  emit('pick', entry.node)
  open.value = false
})

watch(open, (value) => {
  if (!value) return
  query.value = props.initialQuery ?? ''
  category.value = null
  list.reset()
  picker.prepare()
}, { immediate: true })

const sidebar = computed(() => [
  { id: null, label: t(trigger.value ? 'automations.picker.allTriggers' : 'automations.picker.all'), count: picker.entries.value.length },
  ...picker.categories.value,
])

function selectCategory(id: string | null) {
  category.value = id
  input.value?.inputRef?.focus()
}

function focusSearch(e: Event) {
  e.preventDefault()
  input.value?.inputRef?.focus()
}

function closeFocus(e: Event) {
  if (list.wasChosen()) e.preventDefault()
}
</script>

<template>
  <UModal
    v-model:open="open"
    :title="t(trigger ? 'automations.picker.triggerTitle' : 'automations.picker.title')"
    :content="{ onOpenAutoFocus: focusSearch, onCloseAutoFocus: closeFocus }"
    :ui="{
      content: 'w-[95vw] max-w-[840px] h-[min(620px,85dvh)] max-h-[85dvh] divide-y-0',
      header: 'border-b border-default min-h-0 py-3 sm:px-4',
      body: 'p-0 sm:p-0 flex flex-col min-h-0 overflow-hidden',
      footer: 'border-t border-default py-2 sm:px-4 max-sm:hidden',
      close: 'top-2.5 end-2.5',
    }"
  >
    <template #body>
      <div class="flex flex-col flex-1 min-h-0" data-testid="node-picker" data-mode="browse">
        <div class="px-2 py-1.5 border-b border-default">
          <UInput
            ref="input"
            v-model="query"
            icon="i-lucide-search"
            variant="none"
            size="lg"
            class="w-full"
            role="combobox"
            aria-autocomplete="list"
            :aria-expanded="true"
            :aria-controls="list.listId"
            :aria-activedescendant="list.activeId.value"
            :aria-label="t(trigger ? 'automations.picker.searchTriggers' : 'automations.picker.search')"
            :placeholder="category ? t('automations.picker.searchIn', { category: categoryName }) : t(trigger ? 'automations.picker.searchTriggers' : 'automations.picker.search')"
            data-testid="node-search"
            @keydown="list.onKeydown"
          />
        </div>
        <div class="flex flex-1 min-h-0 max-sm:flex-col">
          <nav
            v-if="picker.categories.value.length > 1"
            class="shrink-0 sm:w-[180px] sm:border-e border-default p-2 flex sm:flex-col gap-0.5 max-sm:overflow-x-auto max-sm:border-b"
            :aria-label="t('automations.picker.categories')"
            data-testid="node-categories"
          >
            <button
              v-for="c in sidebar"
              :key="c.id ?? 'all'"
              type="button"
              class="flex items-center justify-between gap-2 rounded-md px-2.5 py-1.5 text-sm text-start shrink-0 focus-visible:outline-2 focus-visible:outline-primary"
              :class="category === c.id ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:bg-elevated/60 hover:text-default'"
              :aria-pressed="category === c.id"
              @click="selectCategory(c.id)"
            >
              <span class="truncate">{{ c.label }}</span>
              <span class="text-xs text-dimmed tabular-nums max-sm:hidden">{{ c.count }}</span>
            </button>
          </nav>
          <div class="flex-1 min-h-0 min-w-0 overflow-y-auto p-2 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary" tabindex="0" data-testid="node-results">
            <p v-if="searching && category && results.length" class="flex items-center gap-1 px-3 pt-1 pb-2 text-xs text-muted">
              {{ t('automations.picker.scoped', { category: categoryName }) }}
              <UButton size="xs" color="neutral" variant="link" class="p-0" @click="selectCategory(null)">
                {{ t('automations.picker.searchAll') }}
              </UButton>
            </p>
            <div :id="list.listId" role="listbox" :aria-label="t('automations.picker.results')">
              <div v-for="g in groups" :key="g.id" role="group" :aria-labelledby="g.label ? `${list.listId}-${g.id}` : undefined" :aria-label="g.label ? undefined : categoryName || t('automations.picker.results')" class="not-first:mt-3">
                <p v-if="g.label && g.entries.length" :id="`${list.listId}-${g.id}`" class="px-3 pt-1 pb-1 text-xs font-medium text-muted">
                  {{ g.label }}
                </p>
                <AutomationsNodeRow
                  v-for="entry in g.entries"
                  :key="`${g.id}:${entry.node.type}`"
                  :entry="entry"
                  :row-id="list.rowId(`${g.id}:${entry.node.type}`)"
                  :active="list.activeId.value === list.rowId(`${g.id}:${entry.node.type}`)"
                  :show-category="searching && !category"
                  @pick="list.choose(entry)"
                  @hover="list.active.value = rows.findIndex(r => r.key === `${g.id}:${entry.node.type}`)"
                />
              </div>
            </div>
            <div v-if="!rows.length" class="py-12 px-6 text-center" data-testid="node-empty">
              <UIcon name="i-lucide-search-x" class="size-6 text-dimmed mb-2" />
              <template v-if="searching">
                <p class="text-sm text-highlighted">
                  {{ category ? t('automations.picker.noneIn', { category: categoryName, query: query.trim() }) : t('automations.picker.none', { query: query.trim() }) }}
                </p>
                <p class="text-sm text-muted mt-1">
                  {{ elsewhere ? t('automations.picker.otherMatches', elsewhere) : t('automations.picker.noneHelp') }}
                </p>
                <UButton v-if="elsewhere" size="sm" color="neutral" variant="outline" class="mt-3" data-testid="node-search-all" @click="selectCategory(null)">
                  {{ t('automations.picker.searchAll') }}
                </UButton>
              </template>
              <p v-else class="text-sm text-muted">
                {{ t('automations.picker.empty') }}
              </p>
            </div>
          </div>
        </div>
      </div>
    </template>
    <template #footer>
      <div class="flex items-center gap-4 text-xs text-muted w-full">
        <span class="flex items-center gap-1"><UKbd value="arrowup" /><UKbd value="arrowdown" />{{ t('automations.picker.move') }}</span>
        <span class="flex items-center gap-1"><UKbd value="enter" />{{ t('automations.picker.add') }}</span>
        <span class="flex items-center gap-1"><UKbd value="escape" />{{ t('automations.picker.close') }}</span>
        <span class="ms-auto tabular-nums">{{ t(trigger ? 'automations.picker.countTriggers' : 'automations.picker.count', picker.entries.value.length) }}</span>
      </div>
    </template>
  </UModal>
</template>
