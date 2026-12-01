<script setup lang="ts">
import type { FieldContext } from './SettingField.vue'

type Rule = Record<string, unknown>

const props = defineProps<{ schema: SettingSchema, matchSchema?: SettingSchema, path: string, names: string[] }>()
const rules = defineModel<Rule[] | undefined>('rules')
const match = defineModel<string | undefined>('match')
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t } = useI18n()
const { summarize } = useStepSummary()
const catalogue = useWorkflowNodes()

const itemSchema = computed(() => props.schema.items as ObjectSchema)
const valueSchema = computed(() => itemSchema.value.properties?.value ?? { 'x-type': 'any' as const })
const operandSchema = computed(() => itemSchema.value.properties?.operand ?? { 'x-type': 'any' as const })
const operators = computed(() => (itemSchema.value.properties?.operator?.enum ?? []) as string[])
const rows = computed(() => rules.value ?? [])

const textOperators = ['equals', 'not-equals', 'contains', 'not-contains', 'starts-with', 'ends-with', 'matches']
const unary = ['exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty']
const byType: Partial<Record<ValueType, string[]>> = {
  'string': [...textOperators, 'is-empty', 'is-not-empty', 'exists', 'not-exists'],
  'number': ['equals', 'not-equals', 'gt', 'gte', 'lt', 'lte', 'exists', 'not-exists'],
  'date-time': ['gt', 'gte', 'lt', 'lte', 'equals', 'not-equals', 'exists', 'not-exists'],
  'duration': ['gt', 'gte', 'lt', 'lte', 'equals', 'not-equals', 'exists', 'not-exists'],
  'boolean': ['equals', 'not-equals', 'exists', 'not-exists'],
  'string-list': ['contains', 'not-contains', 'is-empty', 'is-not-empty', 'exists', 'not-exists'],
  'list': ['is-empty', 'is-not-empty', 'exists', 'not-exists'],
  'folder': ['exists', 'not-exists'],
  'file': ['exists', 'not-exists'],
  'tag': ['exists', 'not-exists'],
}

function valueType(rule: Rule): ValueType {
  const v = rule.value
  if (isRefBinding(v)) return findChoice(ctx.value.choices, v.ref)?.type ?? 'any'
  if (isTemplate(v) || typeof v === 'string') return 'string'
  if (typeof v === 'number') return 'number'
  if (typeof v === 'boolean') return 'boolean'
  return 'any'
}

function operatorItems(rule: Rule) {
  const allowed = byType[valueType(rule)]
  const list = allowed ? allowed.filter(o => operators.value.includes(o)) : operators.value
  return list.map(o => ({ label: catalogue.enumLabel(ctx.value.node, [...props.names, 'operator'], o), value: o }))
}

function compareSchema(rule: Rule): SettingSchema {
  const type = valueType(rule)
  const operator = String(rule.operator ?? '')
  const text = ['contains', 'not-contains', 'starts-with', 'ends-with', 'matches'].includes(operator)
  const shown: ValueType = type === 'string-list' || text ? 'string' : ['number', 'boolean', 'date-time', 'duration', 'string'].includes(type) ? type : 'any'
  return { ...operandSchema.value, 'x-type': shown }
}

function caseApplies(rule: Rule) {
  const type = valueType(rule)
  return ['string', 'string-list', 'any'].includes(type) && textOperators.includes(String(rule.operator ?? ''))
}

function label(rule: Rule, i: number) {
  const text = summarize({ id: '', type: ctx.value.node?.type ?? '', settings: { rules: [rule] } }, ctx.value.sourceLabel)
  return text || t('automations.rules.new', { n: i + 1 })
}

function update(index: number, key: string, value: unknown) {
  const next = rows.value.map(r => ({ ...r }))
  const row = next[index]!
  if (value === undefined) delete row[key]
  else row[key] = value
  if (key === 'value' || key === 'operator') {
    const allowed = operatorItems(row).map(o => o.value)
    if (row.operator && !allowed.includes(String(row.operator))) delete row.operator
    if (unary.includes(String(row.operator))) delete row.operand
    if (!caseApplies(row)) delete row.caseSensitive
  }
  rules.value = next
  ctx.value.touch(pointer(pointer(props.path, index), key))
}

function operatorError(index: number) {
  const at = pointer(pointer(props.path, index), 'operator')
  return ctx.value.issues.find(x => x.path === at && x.severity === 'error')?.message
}

function add() {
  rules.value = [...rows.value, {}]
}

function remove(index: number) {
  rules.value = rows.value.filter((_, i) => i !== index)
}

const matchItems = computed(() => [
  { label: t('automations.rules.matchAll'), value: 'all' },
  { label: t('automations.rules.matchAny'), value: 'any' },
])
</script>

<template>
  <div class="space-y-3" :data-testid="`setting-${path}`">
    <div v-if="matchSchema && rows.length > 1" class="flex flex-wrap items-center gap-2 text-sm">
      <span class="text-muted">{{ t('automations.rules.match') }}</span>
      <USelect :model-value="match ?? 'all'" :items="matchItems" size="sm" variant="soft" :disabled="ctx.readonly" class="w-48" data-testid="rules-match" @update:model-value="match = $event === 'all' ? undefined : String($event)" />
    </div>
    <div v-for="(rule, i) in rows" :key="i" class="rounded-md bg-elevated/50 p-3 space-y-3" :data-testid="`row-${path}-${i}`">
      <div class="flex items-center gap-2">
        <span class="flex-1 min-w-0 truncate text-sm font-medium text-highlighted" data-testid="rule-label">{{ label(rule, i) }}</span>
        <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.rules.remove', { n: i + 1 })" :disabled="ctx.readonly" @click="remove(i)" />
      </div>
      <AutomationsSettingField
        :model-value="rule.value"
        :schema="valueSchema"
        name="value"
        :names="[...names, 'value']"
        :path="pointer(pointer(path, i), 'value')"
        :label="t('automations.rules.value')"
        prefer-reference
        compact
        @update:model-value="update(i, 'value', $event)"
      />
      <UFormField :label="t('automations.rules.operator')" size="sm" :error="operatorError(i)" :data-testid="`setting-${pointer(pointer(path, i), 'operator')}`" :data-issue="operatorError(i) ? 'error' : undefined">
        <USelect
          :model-value="rule.operator as string | undefined"
          :items="operatorItems(rule)"
          :placeholder="t('automations.rules.operator')"
          :disabled="ctx.readonly"
          class="w-full"
          @update:model-value="update(i, 'operator', $event)"
        />
      </UFormField>
      <AutomationsSettingField
        v-if="!unary.includes(String(rule.operator ?? ''))"
        :model-value="rule.operand"
        :schema="compareSchema(rule)"
        name="operand"
        :names="[...names, 'operand']"
        :path="pointer(pointer(path, i), 'operand')"
        :label="t('automations.rules.operand')"
        compact
        @update:model-value="update(i, 'operand', $event)"
      />
      <USwitch
        v-if="caseApplies(rule)"
        :model-value="rule.caseSensitive === true"
        :label="t('automations.rules.caseSensitive')"
        size="sm"
        :disabled="ctx.readonly"
        @update:model-value="update(i, 'caseSensitive', $event || undefined)"
      />
    </div>
    <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.rules.add')" :disabled="ctx.readonly || rows.length >= (schema.maxItems ?? 20)" data-testid="add-row" @click="add" />
  </div>
</template>
