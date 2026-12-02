<script setup lang="ts">
import type { TreeItem } from '@nuxt/ui'

const props = defineProps<{ choices: ValueChoice[], want: ValueType, sourceLabel: (source: string) => string, panel?: boolean }>()
const emit = defineEmits<{ pick: [path: string] }>()
const { t, te } = useI18n()

interface Item extends TreeItem {
  value: string
  fits: boolean
  missing: boolean
  type?: ValueType
  trail?: string
  children?: Item[]
}

const search = ref('')

function fieldLabel(choice: ValueChoice) {
  const key = `automations.fields.${choice.label}`
  return te(key) ? t(key) : choice.label
}

function typeLabel(type: ValueType | undefined) {
  return type ? t(`automations.values.types.${type}`) : ''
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

function toItem(choice: ValueChoice): Item {
  return {
    icon: typeIcons[choice.type] ?? 'i-lucide-type',
    label: fieldLabel(choice),
    value: choice.path,
    type: choice.type,
    fits: compatible(props.want, choice.type),
    missing: choice.mayBeMissing,
    children: choice.children?.map(toItem),
  }
}

function group(value: string, label: string, icon: string, children: Item[]): Item {
  return { value, label, icon, fits: false, missing: children.every(c => c.missing), children }
}

const items = computed<Item[]>(() => {
  const filtered = filterChoices(props.choices, props.want)
  const subject = filtered.filter(c => c.source === 'subject')
  const trigger = filtered.filter(c => c.source === triggerId)
  const steps = [...new Set(filtered.map(c => c.source).filter(s => !['subject', triggerId, 'run', 'owner'].includes(s)))]
  const run = filtered.filter(c => c.source === 'run' || c.source === 'owner')
  const result: Item[] = []
  if (subject.length) {
    const file = toItem(subject[0]!)
    result.push({ ...file, label: t('automations.values.currentFile'), icon: 'i-lucide-file' })
  }
  if (trigger.length) result.push(group('group:trigger', props.sourceLabel(triggerId), 'i-lucide-zap', trigger.map(toItem)))
  if (steps.length) {
    result.push(group('group:steps', t('automations.values.previousSteps'), 'i-lucide-workflow', steps.map(id =>
      group(`step:${id}`, props.sourceLabel(id), 'i-lucide-square-dashed', filtered.filter(c => c.source === id).map(toItem)))))
  }
  if (run.length) {
    const own = run.filter(c => c.source === 'run').map(toItem)
    const owner = run.filter(c => c.source === 'owner').map(toItem)
    result.push(group('group:run', props.sourceLabel('run'), 'i-lucide-play', [...own, ...(owner.length ? [group('group:owner', props.sourceLabel('owner'), 'i-lucide-user', owner)] : [])]))
  }
  return result
})

function flatten(list: Item[], trail: string[] = []): Item[] {
  return list.flatMap((item) => {
    const pickable = item.fits && (!item.children?.length || item.type === props.want)
    const here = pickable ? [{ ...item, children: undefined, trail: trail.join(' › ') }] : []
    return [...here, ...flatten(item.children ?? [], item.value.startsWith('group:steps') ? trail : [...trail, String(item.label)])]
  })
}

const results = computed(() => {
  const q = search.value.trim().toLowerCase()
  if (!q) return []
  return flatten(items.value).filter(i => `${i.trail} ${i.label}`.toLowerCase().includes(q)).slice(0, 50)
})

const expanded = ref<string[]>(items.value.filter(i => i.value.startsWith('group:') && i.value !== 'group:run').map(i => i.value))

function onSelect(e: Event, item: Item) {
  if (item.children?.length && (!item.fits || props.want !== item.type)) return
  if (item.fits) emit('pick', item.value)
  else e.preventDefault()
}
</script>

<template>
  <div :class="panel ? 'flex h-full min-h-0 flex-col' : 'w-80 max-w-[calc(100vw-2rem)]'" data-testid="value-tree">
    <div class="p-1.5 border-b border-default">
      <UInput v-model="search" icon="i-lucide-search" :placeholder="t('automations.values.search')" size="sm" variant="none" :autofocus="!panel" class="w-full" data-testid="value-search" />
    </div>
    <div class="overflow-y-auto p-1" :class="panel ? 'flex-1 min-h-0' : 'max-h-80'">
      <template v-if="search.trim()">
        <ul v-if="results.length" role="listbox" :aria-label="t('automations.values.pick')">
          <li v-for="item in results" :key="item.value" role="option" :aria-selected="false">
            <button type="button" class="w-full flex items-center gap-2 rounded-md px-2 py-1.5 text-start text-sm hover:bg-elevated focus-visible:bg-elevated focus-visible:outline-none" @click="emit('pick', item.value)">
              <UIcon :name="String(item.icon)" class="size-4 shrink-0 text-muted" />
              <span class="min-w-0 flex-1">
                <span class="block truncate text-default">{{ item.label }}</span>
                <span v-if="item.trail" class="block truncate text-meta text-muted">{{ item.trail }}</span>
              </span>
              <span class="text-meta text-dimmed shrink-0">{{ typeLabel(item.type) }}</span>
            </button>
          </li>
        </ul>
        <p v-else class="px-2 py-3 text-sm text-muted">
          {{ t('automations.values.noMatch') }}
        </p>
      </template>
      <UTree
        v-else-if="items.length"
        v-model:expanded="expanded"
        :items="items"
        :get-key="(item: Item) => item.value"
        :aria-label="t('automations.values.pick')"
        @select="(e: Event, item: Item) => onSelect(e, item)"
      >
        <template #item-label="{ item }">
          <span class="min-w-0 truncate" :class="item.fits ? 'text-default' : item.value.startsWith('group:') || item.value.startsWith('step:') ? 'text-highlighted font-medium' : 'text-muted'">{{ item.label }}</span>
          <UBadge v-if="item.missing && item.fits" color="warning" variant="subtle" size="sm" class="ms-1.5">
            {{ t('automations.values.mayBeMissing') }}
          </UBadge>
        </template>
        <template #item-trailing="{ item }">
          <span v-if="item.type && item.fits && (!item.children?.length || item.type === want)" class="text-meta text-dimmed">{{ typeLabel(item.type) }}</span>
        </template>
      </UTree>
      <p v-else class="px-2 py-3 text-sm text-muted">
        {{ t('automations.values.none') }}
      </p>
    </div>
  </div>
</template>
