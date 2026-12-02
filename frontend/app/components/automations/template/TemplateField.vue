<script setup lang="ts">
import { markdownFit, type MarkdownFit } from '~/editor/markdown'

const props = withDefaults(defineProps<{
  choices: ValueChoice[]
  sourceLabel: (source: string) => string
  sourceIcon?: (source: string) => string | undefined
  id?: string
  label: string
  placeholder?: string
  multiline?: boolean
  disabled?: boolean
  describedby?: string
  invalid?: boolean
  format?: TextFormat
  tokens?: boolean
  maxLength?: number
  notice?: string
}>(), { format: 'plain', tokens: true })
const model = defineModel<string>({ default: '' })
const source = defineModel<boolean>('source', { default: false })
const { t } = useI18n()

const expanded = ref(false)
const fit = ref<MarkdownFit>('exact')

function decide() {
  fit.value = props.format === 'markdown' ? markdownFit(model.value ?? '', props.tokens) : 'exact'
}
decide()
watch([source, () => props.format], ([value]) => {
  if (!value) decide()
})

const visual = computed(() => !source.value && fit.value === 'exact')
const fitNotice = computed(() => source.value || fit.value === 'exact' ? undefined : t(`automations.template.fit.${fit.value}`))

defineExpose({
  expand: () => { expanded.value = true },
  canVisual: computed(() => fit.value !== 'unsupported' || source.value),
})
</script>

<template>
  <div class="space-y-1.5">
    <UAlert
      v-if="notice"
      color="neutral"
      variant="subtle"
      icon="i-lucide-info"
      :description="notice"
      :ui="{ root: 'px-2.5 py-2', description: 'text-xs' }"
      data-testid="template-notice"
    />
    <div v-if="fitNotice" class="flex items-start gap-2 text-xs text-muted" data-testid="template-fit">
      <UIcon name="i-lucide-info" class="size-4 shrink-0" />
      <span class="flex-1">{{ fitNotice }}</span>
      <UButton
        v-if="fit === 'rewrites' && !disabled"
        size="xs"
        color="neutral"
        variant="link"
        class="p-0"
        :label="t('automations.template.fit.editVisually')"
        data-testid="template-edit-visually"
        @click="fit = 'exact'"
      />
    </div>
    <AutomationsTemplateInput
      v-if="visual"
      :id="id"
      :key="`${format}-${tokens}`"
      v-model="model"
      :choices="choices"
      :source-label="sourceLabel"
      :source-icon="sourceIcon"
      :multiline="multiline"
      :placeholder="placeholder"
      :disabled="disabled"
      :describedby="describedby"
      :label="label"
      :invalid="invalid"
      :format="format"
      :tokens="tokens"
    />
    <UTextarea
      v-else
      :id="id"
      v-model="model"
      :rows="multiline || format !== 'plain' ? 4 : 1"
      autoresize
      :maxrows="16"
      :maxlength="maxLength"
      :placeholder="placeholder"
      :disabled="disabled"
      :color="invalid ? 'error' : undefined"
      :highlight="invalid"
      class="w-full"
      :ui="{ base: 'font-mono text-xs' }"
      :aria-describedby="describedby"
      data-testid="value-template"
    />
    <AutomationsTemplateExpandedTemplateEditor
      v-model:open="expanded"
      v-model="model"
      :title="label"
      :choices="choices"
      :source-label="sourceLabel"
      :source-icon="sourceIcon"
      :format="format"
      :tokens="tokens"
      :multiline="multiline"
      :max-length="maxLength"
      :placeholder="placeholder"
      :start-in-source="!visual"
      @applied="nextTick(decide)"
    />
  </div>
</template>
