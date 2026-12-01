<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

interface Value { key: string, type?: string, description?: string | null, required?: boolean }

const props = defineProps<{ schema: SettingSchema, path: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const root = ref<HTMLElement | null>(null)
const catalogue = useWorkflowNodes()
const { fields, loaded, refresh } = useFields()
if (!loaded.value) refresh().catch(() => {})

const rows = computed(() => (Array.isArray(model.value) ? model.value : []) as Value[])
const max = computed(() => props.schema.maxItems ?? 30)
const item = computed(() => props.schema.items as ObjectSchema | undefined)
const typeSchema = computed(() => item.value?.properties?.type)
const types = computed(() => (typeSchema.value?.enum ?? []).map(v => ({ label: catalogue.enumLabel(ctx.value.node, [props.path.slice(1), 'type'], v), value: v })))
const reserved = ['missing', 'ai']

function title(key: string) {
  const schema = item.value?.properties?.[key]
  return schema ? catalogue.settingTitle(ctx.value.node, [props.path.slice(1), key], schema) : key
}

function help(key: string) {
  const schema = item.value?.properties?.[key]
  return schema ? catalogue.settingDescription(ctx.value.node, [props.path.slice(1), key], schema) : ''
}

function commit(next: Value[]) {
  model.value = next.length ? next : undefined
}

function keyOf(text: string) {
  const words = text.normalize('NFKD').replace(/[̀-ͯ]/g, '').split(/[^a-zA-Z0-9]+/).filter(Boolean)
  const joined = words.map((w, i) => i === 0 ? w.charAt(0).toLowerCase() + w.slice(1) : w.charAt(0).toUpperCase() + w.slice(1)).join('').replace(/^[^a-z]+/, '')
  let key = (joined || 'value').slice(0, 36)
  const taken = new Set([...rows.value.map(r => r.key), ...reserved])
  for (let n = 2; taken.has(key); n++) key = `${(joined || 'value').slice(0, 36)}${n}`
  return key
}

const fieldTypes: Record<string, string> = { 'number': 'number', 'date': 'date', 'boolean': 'boolean', 'list': 'text-list' }

function add(field?: FieldDefinition) {
  const row: Value = field
    ? { key: keyOf(field.key), type: fieldTypes[field.type] ?? 'text', description: field.label }
    : { key: '', type: 'text' }
  commit([...rows.value, row])
  if (!field) nextTick(() => root.value?.querySelector<HTMLInputElement>(`input[data-value-index="${rows.value.length - 1}"], [data-value-index="${rows.value.length - 1}"] input`)?.focus())
}

function patch(index: number, change: Partial<Value>) {
  commit(rows.value.map((r, i) => i === index ? { ...r, ...change } : r))
}

function remove(index: number) {
  commit(rows.value.filter((_, i) => i !== index))
}

function rowError(index: number, key?: string) {
  const prefix = key ? `${props.path}/${index}/${key}` : `${props.path}/${index}`
  return ctx.value.issues.find(i => i.severity === 'error' && (i.path === prefix || i.path?.startsWith(`${prefix}/`)))?.message
}

const fieldItems = computed(() => fields.value
  .filter(f => !rows.value.some(r => r.key === keyOf(f.key)))
  .map(f => ({ label: f.label, description: f.key, icon: fieldTypeIcons[f.type], onSelect: () => add(f) })))

const samples: Record<string, unknown> = { 'text': 'text', 'number': 12.5, 'integer': 3, 'boolean': true, 'date': '2026-12-01', 'text-list': ['text'] }
const preview = computed(() => {
  const out: Record<string, unknown> = {}
  for (const r of rows.value) if (r.key) out[r.key] = samples[r.type ?? 'text'] ?? 'text'
  out.missing = []
  return JSON.stringify(out, null, 2)
})
</script>

<template>
  <div ref="root" class="space-y-3" data-testid="ai-values">
    <ol v-if="rows.length" class="space-y-2">
      <li v-for="(row, i) in rows" :key="i" class="rounded-md ring ring-inset ring-default p-3 space-y-2" :data-testid="`value-${i}`">
        <div class="flex items-start gap-2">
          <UFormField :label="title('key')" :error="rowError(i, 'key')" size="sm" class="flex-1 min-w-0">
            <UInput
              :model-value="row.key"
              :data-value-index="i"
              :placeholder="t('automations.ai.values.keyPlaceholder')"
              :disabled="ctx.readonly"
              maxlength="40"
              size="sm"
              class="w-full font-mono"
              data-testid="value-key"
              @update:model-value="patch(i, { key: String($event) })"
            />
          </UFormField>
          <UFormField :label="title('type')" size="sm" class="w-36 shrink-0">
            <USelect :model-value="row.type ?? 'text'" :items="types" :disabled="ctx.readonly" size="sm" class="w-full" data-testid="value-type" @update:model-value="patch(i, { type: String($event) })" />
          </UFormField>
          <UButton
            v-if="!ctx.readonly"
            icon="i-lucide-trash-2"
            size="xs"
            color="neutral"
            variant="ghost"
            class="mt-6"
            :aria-label="t('automations.ai.values.remove', { name: row.key || t('automations.ai.values.untitled') })"
            data-testid="value-remove"
            @click="remove(i)"
          />
        </div>
        <UFormField :label="title('description')" :help="i === 0 ? help('description') : undefined" :error="rowError(i, 'description')" size="sm">
          <UInput :model-value="row.description ?? ''" :disabled="ctx.readonly" maxlength="500" size="sm" class="w-full" data-testid="value-description" @update:model-value="patch(i, { description: String($event) || undefined })" />
        </UFormField>
        <UCheckbox :model-value="!!row.required" :label="title('required')" :description="i === 0 ? help('required') : undefined" :disabled="ctx.readonly" size="sm" data-testid="value-required" @update:model-value="patch(i, { required: $event === true ? true : undefined })" />
      </li>
    </ol>
    <p v-else class="text-sm text-muted">
      {{ t('automations.ai.values.empty') }}
    </p>
    <div v-if="!ctx.readonly && rows.length < max" class="flex flex-wrap gap-2">
      <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.ai.values.add')" data-testid="value-add" @click="add()" />
      <UDropdownMenu :items="fieldItems" :content="{ align: 'start' }" :ui="{ content: 'max-h-72' }">
        <UButton icon="i-lucide-list-plus" size="sm" color="neutral" variant="ghost" :label="t('automations.ai.values.fromField')" trailing-icon="i-lucide-chevron-down" :disabled="!fieldItems.length" data-testid="value-from-field" />
      </UDropdownMenu>
    </div>
    <div v-if="rows.some(r => r.key)" class="space-y-1">
      <p class="text-xs font-medium text-muted">
        {{ t('automations.ai.values.preview') }}
      </p>
      <pre class="rounded-md bg-elevated/50 p-3 text-xs font-mono text-default overflow-x-auto" data-testid="value-preview">{{ preview }}</pre>
      <p class="text-meta text-muted">
        {{ t('automations.ai.values.previewHelp', { ref: `steps.${ctx.stepId}.${rows.find(r => r.key)?.key}` }) }}
      </p>
    </div>
  </div>
</template>
