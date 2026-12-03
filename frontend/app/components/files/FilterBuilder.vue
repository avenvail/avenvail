<script setup lang="ts">
const props = defineProps<{ q: string, parts: SearchPart[] }>()
const emit = defineEmits<{ change: [q: string] }>()

const { t, te } = useI18n()
const { fields } = useFields()
const { tags } = useTags()
const { folders, path } = useFolders()

type Kind = 'tag' | 'type' | 'in' | FieldType
interface Row { property: string, operator: string, values: string[], raw?: string, problem?: string }

const typeValues = ['image', 'video', 'audio', 'document', 'text', 'archive', 'other']

const operators: Record<Kind, string[]> = {
  'text': ['contains', 'not-contains', 'has', 'empty'],
  'long-text': ['contains', 'not-contains', 'has', 'empty'],
  'link': ['contains', 'not-contains', 'has', 'empty'],
  'choice': ['is', 'is-not', 'has', 'empty'],
  'list': ['includes', 'excludes', 'has', 'empty'],
  'number': ['eq', 'gt', 'gte', 'lt', 'lte', 'has', 'empty'],
  'date': ['on', 'after', 'on-or-after', 'before', 'on-or-before', 'has', 'empty'],
  'boolean': ['yes', 'no', 'has', 'empty'],
  'tag': ['any-of', 'none-of', 'has', 'empty'],
  'type': ['is', 'is-not'],
  'in': ['in', 'not-in'],
}
const negative = ['not-contains', 'is-not', 'excludes', 'none-of', 'not-in', 'empty']
const unary = ['has', 'empty', 'yes', 'no']
const comparisons: Record<string, SearchOp> = { 'gt': '>', 'gte': '>=', 'lt': '<', 'lte': '<=', 'after': '>', 'on-or-after': '>=', 'before': '<', 'on-or-before': '<=' }

const rows = ref<Row[]>([])
let base = { q: '', parts: [] as SearchPart[] }

function fieldOf(property: string) {
  return property.startsWith('field:') ? fields.value.find(f => f.id === property.slice(6)) : undefined
}

function kindOf(property: string): Kind | undefined {
  if (property === 'tag' || property === 'type' || property === 'in') return property
  return fieldOf(property)?.type
}

function keyOf(property: string) {
  return fieldOf(property)?.key ?? property
}

function rowOf(part: SearchPart): Row {
  const raw = base.q.slice(part.start, part.start + part.length).trim()
  const property = part.property === 'field' ? `field:${part.fieldId}` : part.property ?? ''
  const kind = kindOf(property)
  const fallback: Row = { property, operator: '', values: [], raw, problem: part.problem ? problemText(part.problem) : undefined }
  if (part.problem || !kind) return fallback
  if (part.op === ':' && part.values.length === 0) return { property, operator: part.negated ? 'empty' : 'has', values: [] }
  if (part.op !== ':') {
    const operator = Object.entries(comparisons).find(([o, op]) => op === part.op && operators[kind].includes(o))?.[0]
    return operator && !part.negated ? { property, operator, values: [...part.values] } : fallback
  }
  if (kind === 'boolean') {
    const value = part.values.length === 1 ? part.values[0]!.toLowerCase() : ''
    const yes = ['yes', 'true'].includes(value)
    return !part.negated && (yes || ['no', 'false'].includes(value)) ? { property, operator: yes ? 'yes' : 'no', values: [] } : fallback
  }
  if (kind === 'number' || kind === 'date') {
    return !part.negated && part.values.length === 1 ? { property, operator: kind === 'date' ? 'on' : 'eq', values: [...part.values] } : fallback
  }
  const list = operators[kind]
  const operator = list.find(o => !unary.includes(o) && negative.includes(o) === part.negated)
  if (!operator) return fallback
  if (kind === 'type') return { property, operator, values: part.values.map(v => v.toLowerCase()) }
  if (kind === 'tag') return { property, operator, values: part.ids.map(id => tags.value.find(tag => tag.id === id)?.name ?? '').filter(Boolean) }
  if (kind === 'in') return { property, operator, values: part.ids.map(id => path(id).map(f => f.name).join('/')) }
  return { property, operator, values: [...part.values] }
}

function filterOf(row: Row): SearchFilter | string | null {
  if (row.raw !== undefined) return row.raw
  const kind = kindOf(row.property)
  if (!kind || !row.operator) return null
  const key = keyOf(row.property)
  if (row.operator === 'has' || row.operator === 'empty') return { key, op: ':', negated: row.operator === 'empty', values: [] }
  if (row.operator === 'yes' || row.operator === 'no') return { key, op: ':', negated: false, values: [row.operator] }
  const values = row.values.map(v => v.trim()).filter(Boolean)
  if (!values.length) return null
  return { key, op: comparisons[row.operator] ?? ':', negated: negative.includes(row.operator), values: comparisons[row.operator] ? values.slice(0, 1) : values }
}

function problemText(problem: SearchProblem) {
  return te(`searchErrors.${problem.code}`) ? t(`searchErrors.${problem.code}`, problem.args) : problem.message
}

function emitChange() {
  const filters = rows.value.map(filterOf).filter((f): f is SearchFilter | string => f !== null)
  emit('change', withSearchFilters(base.q, base.parts, filters))
}

/** Loads the rows from the query; call it when the builder opens, with the parts parsed from that query. */
function reset() {
  base = { q: props.q, parts: props.parts }
  rows.value = props.parts.filter(p => p.kind === 'filter').map(rowOf)
  if (!rows.value.length) add()
}

function add() {
  rows.value.push({ property: '', operator: '', values: [] })
}

function remove(index: number) {
  rows.value.splice(index, 1)
  emitChange()
}

function setProperty(index: number, property: string) {
  const kind = kindOf(property)
  rows.value[index] = { property, operator: kind ? operators[kind][0]! : '', values: [] }
  emitChange()
}

function setOperator(index: number, operator: string) {
  const row = rows.value[index]!
  rows.value[index] = { ...row, operator, values: unary.includes(operator) ? [] : comparisons[operator] ? row.values.slice(0, 1) : row.values }
  emitChange()
}

function setValues(index: number, values: string[]) {
  rows.value[index] = { ...rows.value[index]!, values }
  emitChange()
}

const propertyItems = computed(() => [
  [
    { label: t('search.property.tag'), value: 'tag', icon: 'i-lucide-tag' },
    { label: t('search.property.type'), value: 'type', icon: 'i-lucide-file-type' },
    { label: t('search.property.in'), value: 'in', icon: 'i-lucide-folder' },
  ],
  fields.value.map(f => ({
    label: f.label,
    value: `field:${f.id}`,
    icon: 'i-lucide-text-cursor-input',
    disabled: reservedSearchKeys.includes(f.key),
    description: reservedSearchKeys.includes(f.key) ? t('search.reservedKey', { key: f.key }) : undefined,
  })),
])

function operatorItems(row: Row) {
  const kind = kindOf(row.property)
  return kind ? operators[kind].map(o => ({ label: t(`search.op.${o}`), value: o })) : []
}

const typeItems = computed(() => typeValues.map(v => ({ label: t(`files.type.${v}`), value: v })))
const tagItems = computed(() => tags.value.map(tag => tag.name))
const folderItems = computed(() => folders.value.map(f => path(f.id).map(x => x.name).join('/')).sort((a, b) => a.localeCompare(b)))

function propertyLabel(row: Row) {
  return row.property.startsWith('field:') ? fieldOf(row.property)?.label : row.property ? t(`search.property.${row.property}`) : undefined
}

defineExpose({ reset })
</script>

<template>
  <div class="space-y-3 p-3 w-[min(30rem,calc(100vw-2rem))]" data-testid="filter-builder">
    <p class="text-sm font-medium text-highlighted">
      {{ t('search.filtersTitle') }}
    </p>
    <div v-for="(row, i) in rows" :key="i" class="rounded-md bg-elevated/50 p-3 space-y-2" :data-testid="`filter-row-${i}`">
      <template v-if="row.raw !== undefined">
        <div class="flex items-start gap-2">
          <div class="flex-1 min-w-0">
            <code class="text-sm break-all">{{ row.raw }}</code>
            <p v-if="row.problem" class="text-meta text-error mt-1">
              {{ row.problem }}
            </p>
            <p v-else class="text-meta text-muted mt-1">
              {{ t('search.editInSearch') }}
            </p>
          </div>
          <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('search.removeFilter')" @click="remove(i)" />
        </div>
      </template>
      <template v-else>
        <div class="flex items-center gap-2">
          <USelectMenu
            :model-value="row.property || undefined" :items="propertyItems" value-key="value" :placeholder="t('search.chooseProperty')"
            :search-input="{ placeholder: t('search.findProperty') }" class="flex-1 min-w-0" :aria-label="t('search.property.label')" data-testid="filter-property"
            @update:model-value="setProperty(i, String($event))"
          >
            <template #default>
              <span class="truncate" :class="{ 'text-dimmed': !row.property }">{{ propertyLabel(row) ?? t('search.chooseProperty') }}</span>
            </template>
          </USelectMenu>
          <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('search.removeFilter')" @click="remove(i)" />
        </div>
        <div v-if="row.property" class="flex flex-wrap gap-2">
          <USelect
            :model-value="row.operator" :items="operatorItems(row)" class="w-44 max-w-full" :aria-label="t('search.op.label')" data-testid="filter-operator"
            @update:model-value="setOperator(i, String($event))"
          />
          <template v-if="!['has', 'empty', 'yes', 'no'].includes(row.operator)">
            <USelectMenu
              v-if="kindOf(row.property) === 'type'" :model-value="row.values" :items="typeItems" value-key="value" multiple class="flex-1 min-w-40"
              :placeholder="t('search.chooseValues')" :aria-label="t('search.value')" data-testid="filter-value" @update:model-value="setValues(i, $event as string[])"
            />
            <USelectMenu
              v-else-if="kindOf(row.property) === 'tag'" :model-value="row.values" :items="tagItems" multiple class="flex-1 min-w-40"
              :placeholder="t('search.chooseValues')" :aria-label="t('search.value')" data-testid="filter-value" @update:model-value="setValues(i, $event as string[])"
            />
            <USelectMenu
              v-else-if="kindOf(row.property) === 'in'" :model-value="row.values[0]" :items="folderItems" class="flex-1 min-w-40"
              :placeholder="t('search.chooseFolder')" :aria-label="t('search.value')" data-testid="filter-value" @update:model-value="setValues(i, [String($event)])"
            />
            <USelectMenu
              v-else-if="kindOf(row.property) === 'choice'" :model-value="row.values" :items="fieldOf(row.property)?.options ?? []" multiple class="flex-1 min-w-40"
              :placeholder="t('search.chooseValues')" :aria-label="t('search.value')" data-testid="filter-value" @update:model-value="setValues(i, $event as string[])"
            />
            <UInputTags
              v-else-if="kindOf(row.property) === 'list'" :model-value="row.values" class="flex-1 min-w-40" :placeholder="t('search.addItem')"
              :aria-label="t('search.value')" data-testid="filter-value" @update:model-value="setValues(i, $event as string[])"
            />
            <UInput
              v-else :model-value="row.values[0] ?? ''" :type="kindOf(row.property) === 'number' ? 'number' : kindOf(row.property) === 'date' ? 'date' : 'text'"
              class="flex-1 min-w-40" :placeholder="t('search.typeValue')" :aria-label="t('search.value')" data-testid="filter-value"
              @update:model-value="setValues(i, [String($event)])"
            />
          </template>
        </div>
      </template>
    </div>
    <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('search.addFilter')" :disabled="rows.length >= 10" data-testid="add-filter" @click="add" />
  </div>
</template>
