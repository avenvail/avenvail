<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, size?: 'sm' | 'md' }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const value = computed({
  get: () => (model.value as { id?: string } | undefined)?.id,
  set: (v: string | undefined) => {
    model.value = v ? { id: v } : undefined
  },
})
</script>

<template>
  <ConnectionsConnectionSelect
    :id="id"
    v-model="value"
    :capability="props.schema['x-capability'] ?? ''"
    :version="props.schema['x-capability-version'] ?? 1"
    :features="props.schema['x-features'] ?? []"
    :placeholder="placeholder"
    :disabled="ctx.readonly"
    :size="size"
  />
</template>
