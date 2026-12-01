<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'
import type { FieldType } from '../../../composables/useApi'

const props = defineProps<{ schema: SettingSchema, names: string[], path: string, required?: boolean }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const { fields, refresh, loaded } = useFields()
if (!loaded.value) refresh().catch(() => {})

const itemSchema = computed(() => props.schema.items as ObjectSchema)
const rows = computed(() => Array.isArray(model.value) ? model.value as Record<string, unknown>[] : [])
const max = computed(() => props.schema.maxItems ?? 20)
const fieldItems = computed(() => fields.value.map(f => ({ label: f.label, value: f.id, description: t(`fields.types.${f.type}`) })))
const others = computed(() => Object.entries(itemSchema.value.properties).filter(([key]) => key !== 'field' && key !== 'value'))

const valueTypes: Record<FieldType, ValueType> = {
  'text': 'string',
  'long-text': 'string',
  'number': 'number',
  'date': 'string',
  'boolean': 'boolean',
  'choice': 'string',
  'list': 'string-list',
  'link': 'string',
}

function definition(row: Record<string, unknown>) {
  const id = (row.field as { id?: string } | undefined)?.id
  return id ? fields.value.find(f => f.id === id) : undefined
}

function valueSchema(row: Record<string, unknown>): SettingSchema {
  const base = itemSchema.value.properties.value!
  const field = definition(row)
  if (!field) return { ...base, 'x-type': 'any' }
  return {
    ...base,
    'x-type': valueTypes[field.type],
    'x-multiline': field.type === 'long-text' || undefined,
    'enum': field.type === 'choice' ? field.options : undefined,
    'x-placeholder': base['x-placeholder'] ?? t('automations.values.clearField'),
  }
}

function update(index: number, key: string, value: unknown) {
  const next = rows.value.map(r => ({ ...r }))
  if (value === undefined) delete next[index]![key]
  else next[index]![key] = value
  if (key === 'field') delete next[index]!.value
  model.value = next
}

function setField(index: number, id: string | undefined) {
  update(index, 'field', id ? { id } : undefined)
}

function add() {
  model.value = [...rows.value, {}]
}

function remove(index: number) {
  const next = rows.value.filter((_, i) => i !== index)
  model.value = next.length || props.required ? next : undefined
}
</script>

<template>
  <div class="space-y-2">
    <ul v-if="rows.length" class="divide-y divide-default border-y border-default">
      <li v-for="(row, i) in rows" :key="i" class="py-3 space-y-2" :data-testid="`row-${path}-${i}`">
        <div class="flex items-center gap-1.5">
          <USelectMenu
            :model-value="(row.field as { id?: string } | undefined)?.id"
            :items="fieldItems"
            value-key="value"
            icon="i-lucide-text-cursor-input"
            :placeholder="t('automations.values.chooseField')"
            :disabled="ctx.readonly"
            size="sm"
            class="flex-1 min-w-0"
            :aria-label="t('automations.values.fieldN', { n: i + 1 })"
            :data-testid="`setting-${pointer(pointer(path, i), 'field')}`"
            @update:model-value="setField(i, $event as string | undefined)"
          >
            <template #empty>
              <NuxtLink to="/settings/fields" class="text-sm text-muted hover:text-highlighted">
                {{ t('automations.values.noFields') }}
              </NuxtLink>
            </template>
          </USelectMenu>
          <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.values.removeItem', { n: i + 1 })" :disabled="ctx.readonly" @click="remove(i)" />
        </div>
        <AutomationsSettingField
          v-if="row.field"
          :key="(row.field as { id?: string }).id"
          :model-value="row.value"
          :schema="valueSchema(row)"
          name="value"
          :names="[...names, 'value']"
          :path="pointer(pointer(path, i), 'value')"
          :siblings="row"
          compact
          @update:model-value="update(i, 'value', $event)"
        />
        <AutomationsSettingField
          v-for="[key, child] in row.field ? others : []"
          :key="key"
          :model-value="row[key]"
          :schema="child"
          :name="key"
          :names="[...names, key]"
          :path="pointer(pointer(path, i), key)"
          :siblings="row"
          compact
          @update:model-value="update(i, key, $event)"
        />
      </li>
    </ul>
    <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.values.addField')" :disabled="ctx.readonly || rows.length >= max" data-testid="add-row" @click="add" />
  </div>
</template>
