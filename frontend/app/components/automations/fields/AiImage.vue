<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

defineProps<{ raw?: boolean, size?: 'sm' | 'md', describedby?: string, fieldId?: string }>()
const model = defineModel<string>({ default: '' })
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const picker = ref<{ open: () => void } | null>(null)
defineExpose({ open: () => picker.value?.open() })
</script>

<template>
  <div class="space-y-1">
    <AutomationsValueRef
      :id="fieldId"
      ref="picker"
      v-model="model"
      want="content"
      :choices="ctx.choices"
      :source-label="ctx.sourceLabel"
      :source-icon="ctx.sourceIcon"
      :raw="raw"
      :disabled="ctx.readonly"
      :size="size"
      :placeholder="t('automations.ai.noImage')"
      :describedby="describedby"
    />
    <p class="text-meta text-muted">
      {{ model ? t('automations.ai.imageSent') : t('automations.ai.imageNotSent') }}
    </p>
  </div>
</template>
