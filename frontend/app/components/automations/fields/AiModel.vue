<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, siblings: Record<string, unknown> }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext> | null>('workflow-field', null)
const { t } = useI18n()

const needs = computed(() => aiStepNeeds(ctx?.value.node, props.siblings))
const connection = computed(() => needs.value?.connectionId)
const { catalog } = useAiModels(connection)

const value = computed({
  get: () => typeof model.value === 'string' && model.value ? model.value : undefined,
  set: (v: string | undefined) => { model.value = v || undefined },
})

const effective = computed(() => needs.value ? effectiveModel(needs.value, catalog.value) : undefined)
const checks = computed(() => {
  if (!needs.value || !effective.value || !catalog.value) return []
  return needs.value.requirements.map(r => ({ key: r.key, support: modelSupport(catalog.value, effective.value, r.features) }))
})
const icons: Record<AiSupport, string> = { supported: 'i-lucide-check', unsupported: 'i-lucide-x', unknown: 'i-lucide-circle-help' }
const colors: Record<AiSupport, string> = { supported: 'text-success', unsupported: 'text-error', unknown: 'text-warning' }
</script>

<template>
  <div class="space-y-1.5" data-testid="ai-model">
    <AiModelPicker :id="id" v-model="value" :connection-id="connection" inherit :disabled="ctx?.readonly" />
    <ul v-if="checks.length" class="space-y-0.5 text-meta" data-testid="ai-model-checks">
      <li v-for="c in checks" :key="c.key" class="flex items-start gap-1.5" :data-support="c.support">
        <UIcon :name="icons[c.support]" class="size-3.5 shrink-0 mt-0.5" :class="colors[c.support]" />
        <span class="text-muted">{{ t(`automations.ai.support.${c.support}`, { feature: t(`automations.ai.check.needs.${c.key}`) }) }}</span>
      </li>
    </ul>
  </div>
</template>
