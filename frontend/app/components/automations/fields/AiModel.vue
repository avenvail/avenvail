<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, placeholder?: string, siblings: Record<string, unknown> }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext> | null>('workflow-field', null)
const { t } = useI18n()

const { needs, effective, problems } = useAiStepModel(() => ctx?.value.node, () => props.siblings)

const value = computed({
  get: () => typeof model.value === 'string' && model.value ? model.value : undefined,
  set: (v: string | undefined) => { model.value = v || undefined },
})
</script>

<template>
  <div class="space-y-1" data-testid="ai-model">
    <AiModelPicker :id="id" v-model="value" :connection-id="needs?.connectionId" :kind="needs?.kind" inherit compact :disabled="ctx?.readonly" />
    <ul v-if="problems.length" class="space-y-0.5 text-meta" data-testid="ai-model-checks">
      <li v-for="p in problems" :key="p.key" class="flex items-start gap-1.5" :class="p.support === 'unsupported' ? 'text-error' : 'text-warning'" :data-support="p.support">
        <UIcon :name="p.support === 'unsupported' ? 'i-lucide-circle-alert' : 'i-lucide-circle-help'" class="size-3.5 shrink-0 mt-0.5" />
        <span>{{ t(`automations.ai.model.${p.support}`, { model: effective, feature: t(`automations.ai.check.needs.${p.key}`) }) }}</span>
      </li>
    </ul>
  </div>
</template>
