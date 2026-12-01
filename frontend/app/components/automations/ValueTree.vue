<script setup lang="ts">
import type { TreeItem } from '@nuxt/ui'

const props = defineProps<{ choices: ValueChoice[], want: ValueType, sourceLabel: (source: string) => string }>()
const emit = defineEmits<{ pick: [path: string] }>()
const { t, te } = useI18n()

interface Item extends TreeItem {
  value: string
  fits: boolean
  missing: boolean
  children?: Item[]
}

function fieldLabel(choice: ValueChoice) {
  const key = `automations.fields.${choice.label}`
  return te(key) ? t(key) : choice.label
}

const typeIcons: Partial<Record<ValueType, string>> = {
  'file': 'i-lucide-file',
  'folder': 'i-lucide-folder',
  'tag': 'i-lucide-tag',
  'number': 'i-lucide-hash',
  'boolean': 'i-lucide-toggle-left',
  'date-time': 'i-lucide-calendar',
  'duration': 'i-lucide-timer',
  'list': 'i-lucide-list',
  'string-list': 'i-lucide-list',
}

const sourceIcons: Record<string, string> = { trigger: 'i-lucide-zap', run: 'i-lucide-play', owner: 'i-lucide-user' }

function toItem(choice: ValueChoice): Item {
  return {
    icon: typeIcons[choice.type] ?? 'i-lucide-type',
    label: fieldLabel(choice),
    value: choice.path,
    fits: compatible(props.want, choice.type),
    missing: choice.mayBeMissing,
    children: choice.children?.map(toItem),
  }
}

const items = computed<Item[]>(() => {
  const filtered = filterChoices(props.choices, props.want)
  const sources = [...new Set(filtered.map(c => c.source))]
  return sources.map((source) => {
    const inSource = filtered.filter(c => c.source === source)
    if (source === 'subject') return { ...toItem(inSource[0]!), label: props.sourceLabel('subject') }
    return { icon: sourceIcons[source] ?? 'i-lucide-square-dashed', label: props.sourceLabel(source), value: `source:${source}`, fits: false, missing: inSource.every(c => c.mayBeMissing), children: inSource.map(toItem) }
  })
})

const expanded = ref<string[]>(items.value.filter(i => i.children?.length && i.value.startsWith('source:')).map(i => i.value))

function onSelect(e: Event, item: Item) {
  if (item.children?.length) return
  if (item.fits) emit('pick', item.value)
  else e.preventDefault()
}
</script>

<template>
  <div class="max-h-80 overflow-y-auto p-1 w-72" data-testid="value-tree">
    <UTree
      v-if="items.length"
      v-model:expanded="expanded"
      :items="items"
      :get-key="(item: Item) => item.value"
      :aria-label="t('automations.values.pick')"
      @select="(e: Event, item: Item) => onSelect(e, item)"
    >
      <template #item-label="{ item }">
        <span :class="item.fits ? 'text-default' : 'text-muted'">{{ item.label }}</span>
        <UBadge v-if="item.missing && item.fits" color="warning" variant="subtle" size="sm" class="ms-1.5">
          {{ t('automations.values.mayBeMissing') }}
        </UBadge>
      </template>
    </UTree>
    <p v-else class="px-2 py-3 text-sm text-muted">
      {{ t('automations.values.none') }}
    </p>
  </div>
</template>
