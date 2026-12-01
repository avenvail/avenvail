<script setup lang="ts">
const props = defineProps<{ context: PickerContext, anchor: { x: number, y: number } }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ pick: [node: NodeItem], browse: [query: string] }>()

const { t } = useI18n()
const picker = useNodePicker(() => props.context)
const query = ref('')
let browsing = false
const input = useTemplateRef<{ inputRef: HTMLInputElement | null }>('input')

const reference = computed(() => {
  const at = props.anchor
  return { getBoundingClientRect: () => DOMRect.fromRect({ x: at.x, y: at.y, width: 0, height: 0 }) }
})

interface Group { id: string, label: string, entries: PickerEntry[] }

const groups = computed<Group[]>(() => {
  if (query.value.trim()) return [{ id: 'results', label: '', entries: picker.search(query.value).slice(0, 12) }]
  const suggested = picker.suggested.value.slice(0, 5)
  const taken = new Set(suggested.map(e => e.node.id))
  const recent = picker.recent.value.filter(e => !taken.has(e.node.id)).slice(0, 5)
  const all: Group[] = []
  if (suggested.length) all.push({ id: 'suggested', label: t('automations.picker.suggested'), entries: suggested })
  if (recent.length) all.push({ id: 'recent', label: t('automations.picker.recent'), entries: recent })
  if (!all.length) {
    for (const c of picker.categories.value) all.push({ id: c.id, label: c.label, entries: picker.byCategory(c.id).filter(e => !e.unavailable) })
  }
  return all
})

const rows = computed<PickerRow[]>(() => groups.value.flatMap(g => g.entries.map(entry => ({ key: `${g.id}:${entry.node.type}`, entry }))))
const list = usePickerList(rows, (entry) => {
  emit('pick', entry.node)
  open.value = false
})

watch(open, (value) => {
  if (!value) return
  query.value = ''
  browsing = false
  list.reset()
  picker.prepare()
}, { immediate: true })

function focusSearch(e: Event) {
  e.preventDefault()
  input.value?.inputRef?.focus()
}

function closeFocus(e: Event) {
  if (list.wasChosen() || browsing) e.preventDefault()
}

function browse() {
  browsing = true
  emit('browse', query.value)
}
</script>

<template>
  <UPopover
    v-model:open="open"
    :reference="reference"
    :content="{ side: 'right', align: 'start', sideOffset: 12, collisionPadding: 12, onOpenAutoFocus: focusSearch, onCloseAutoFocus: closeFocus }"
    :ui="{ content: 'w-[22rem] max-w-[calc(100vw-2rem)] flex flex-col max-h-[min(28rem,70dvh)]' }"
  >
    <template #content>
      <div class="flex flex-col min-h-0" data-testid="node-picker" data-mode="quick">
        <div class="px-1.5 py-1 border-b border-default">
          <UInput
            ref="input"
            v-model="query"
            icon="i-lucide-search"
            variant="none"
            class="w-full"
            role="combobox"
            aria-autocomplete="list"
            :aria-expanded="true"
            :aria-controls="list.listId"
            :aria-activedescendant="list.activeId.value"
            :aria-label="t('automations.picker.search')"
            :placeholder="t('automations.picker.search')"
            data-testid="node-search"
            @keydown="list.onKeydown"
          />
        </div>
        <div class="flex-1 min-h-0 overflow-y-auto p-1.5 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary" tabindex="0">
          <div :id="list.listId" role="listbox" :aria-label="t('automations.picker.results')">
            <div v-for="g in groups" :key="g.id" role="group" :aria-labelledby="g.label ? `${list.listId}-${g.id}` : undefined" :aria-label="g.label ? undefined : t('automations.picker.results')" class="not-first:mt-2">
              <p v-if="g.label && g.entries.length" :id="`${list.listId}-${g.id}`" class="px-3 pt-1 pb-0.5 text-xs font-medium text-muted">
                {{ g.label }}
              </p>
              <AutomationsNodeRow
                v-for="entry in g.entries"
                :key="`${g.id}:${entry.node.type}`"
                :entry="entry"
                compact
                :row-id="list.rowId(`${g.id}:${entry.node.type}`)"
                :active="list.activeId.value === list.rowId(`${g.id}:${entry.node.type}`)"
                @pick="list.choose(entry)"
                @hover="list.active.value = rows.findIndex(r => r.key === `${g.id}:${entry.node.type}`)"
              />
            </div>
          </div>
          <p v-if="!rows.length" class="py-6 px-4 text-center text-sm text-muted" data-testid="node-empty">
            {{ t('automations.picker.none', { query: query.trim() }) }}
          </p>
        </div>
        <div class="border-t border-default p-1.5">
          <UButton block color="neutral" variant="ghost" icon="i-lucide-layout-list" class="justify-start" data-testid="node-browse-all" @click="browse">
            {{ t('automations.picker.browseAll') }}
          </UButton>
        </div>
      </div>
    </template>
  </UPopover>
</template>
