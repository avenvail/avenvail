<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, size?: 'sm' | 'md', siblings?: Record<string, unknown> }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const need = computed(() => capabilityFor(props.schema, props.siblings ?? ctx.value.settings, ctx.value.node?.settings.properties))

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
    :capability="need?.capability ?? ''"
    :version="need?.version ?? 1"
    :features="need?.features ?? []"
    :placeholder="placeholder"
    :disabled="ctx.readonly"
    :size="size"
  />
</template>
