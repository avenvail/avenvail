<script setup lang="ts">
const props = defineProps<{ schema: SettingSchema, names: string[], path: string, required?: boolean, label?: string, inline?: boolean }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<import('../SettingField.vue').FieldContext>>('workflow-field')!
const { t } = useI18n()

const itemSchema = computed(() => props.schema.items as ObjectSchema | undefined)
const rows = computed(() => Array.isArray(model.value) ? model.value as Record<string, unknown>[] : [])
const max = computed(() => props.schema.maxItems ?? 20)
const entries = computed(() => Object.entries(itemSchema.value?.properties ?? {}))
const main = computed(() => entries.value.filter(([, s]) => !s['x-advanced']))
const leading = computed(() => props.inline ? main.value.filter(([, s]) => (s['x-type'] === 'string' && !s['x-multiline']) || s.enum).slice(0, 2) : [])
const rest = computed(() => main.value.filter(entry => !leading.value.includes(entry)))
const catalogue = useWorkflowNodes()
const advanced = computed(() => entries.value.filter(([, s]) => s['x-advanced']))
const required = computed(() => new Set(itemSchema.value?.required ?? []))
const expanded = ref(new Set<number>())

function updateRow(index: number, key: string, value: unknown) {
  const next = rows.value.map(r => ({ ...r }))
  if (value === undefined) delete next[index]![key]
  else next[index]![key] = value
  model.value = next
}

function rowLabel(row: Record<string, unknown>, index: number) {
  const named = Object.values(row).find(v => typeof v === 'string' && v.trim())
  return typeof named === 'string' ? named : t('automations.values.item', { n: index + 1 })
}

function add() {
  model.value = [...rows.value, {}]
}

function remove(index: number) {
  const next = rows.value.filter((_, i) => i !== index)
  model.value = next.length || props.required ? next : undefined
}

function toggle(index: number) {
  const next = new Set(expanded.value)
  if (next.has(index)) next.delete(index)
  else next.add(index)
  expanded.value = next
}

function hasAdvancedValue(row: Record<string, unknown>) {
  return advanced.value.some(([key]) => row[key] !== undefined)
}
</script>

<template>
  <div class="space-y-2">
    <ul v-if="rows.length" class="divide-y divide-default border-y border-default">
      <li v-for="(row, i) in rows" :key="i" class="py-3 space-y-3" :data-testid="`row-${path}-${i}`">
        <div class="flex items-center gap-2">
          <div v-if="leading.length" class="flex-1 min-w-0 grid gap-1.5" :class="leading.length > 1 ? 'grid-cols-[1fr_8rem]' : ''">
            <AutomationsSettingField
              v-for="[key, child] in leading"
              :key="key"
              :model-value="row[key]"
              :schema="{ ...child, 'x-placeholder': child['x-placeholder'] ?? catalogue.settingTitle(ctx.node, [...names, key], child) }"
              :name="key"
              :names="[...names, key]"
              :path="pointer(pointer(path, i), key)"
              :required="required.has(key)"
              :siblings="row"
              hide-label
              compact
              @update:model-value="updateRow(i, key, $event)"
            />
          </div>
          <span v-else class="flex-1 min-w-0 text-sm font-medium text-highlighted truncate">{{ rowLabel(row, i) }}</span>
          <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.values.removeItem', { n: i + 1 })" :disabled="ctx.readonly" @click="remove(i)" />
        </div>
        <AutomationsSettingField
          v-for="[key, child] in rest"
          :key="key"
          :model-value="row[key]"
          :schema="child"
          :name="key"
          :names="[...names, key]"
          :path="pointer(pointer(path, i), key)"
          :required="required.has(key)"
          :siblings="row"
          compact
          @update:model-value="updateRow(i, key, $event)"
        />
        <template v-if="advanced.length">
          <UButton
            size="xs"
            color="neutral"
            variant="link"
            class="px-0"
            :trailing-icon="expanded.has(i) || hasAdvancedValue(row) ? 'i-lucide-chevron-up' : 'i-lucide-chevron-down'"
            :label="t('automations.values.moreOptions')"
            :aria-expanded="expanded.has(i) || hasAdvancedValue(row)"
            @click="toggle(i)"
          />
          <template v-if="expanded.has(i) || hasAdvancedValue(row)">
            <AutomationsSettingField
              v-for="[key, child] in advanced"
              :key="key"
              :model-value="row[key]"
              :schema="child"
              :name="key"
              :names="[...names, key]"
              :path="pointer(pointer(path, i), key)"
              :required="required.has(key)"
              :siblings="row"
              compact
              @update:model-value="updateRow(i, key, $event)"
            />
          </template>
        </template>
      </li>
    </ul>
    <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.values.addItem')" :disabled="ctx.readonly || rows.length >= max" data-testid="add-row" @click="add" />
  </div>
</template>
