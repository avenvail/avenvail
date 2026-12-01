<script setup lang="ts">
const props = defineProps<{
  want: ValueType
  choices: ValueChoice[]
  sourceLabel: (source: string) => string
  sourceIcon?: (source: string) => string | undefined
  id?: string
  raw?: boolean
  disabled?: boolean
  placeholder?: string
  size?: 'sm' | 'md'
  describedby?: string
}>()
const model = defineModel<string>({ default: '' })
const { t } = useI18n()
const { refLabel } = useStepSummary()
const open = ref(false)

const choice = computed(() => model.value ? findChoice(props.choices, model.value) : undefined)
const label = computed(() => model.value ? refLabel(model.value, props.sourceLabel) : '')
const icon = computed(() => {
  if (!model.value) return 'i-lucide-braces'
  if (choice.value?.mayBeMissing) return 'i-lucide-triangle-alert'
  if (!choice.value) return 'i-lucide-circle-help'
  const source = choice.value.source
  if (source === 'subject') return 'i-lucide-file'
  if (source === 'run') return 'i-lucide-play'
  if (source === 'owner') return 'i-lucide-user'
  return props.sourceIcon?.(source) || 'i-lucide-braces'
})

function pick(path: string) {
  model.value = path
  open.value = false
}

defineExpose({ open: () => { open.value = true } })
</script>

<template>
  <UInput
    v-if="raw"
    :id="id"
    v-model="model"
    :disabled="disabled"
    :size="size"
    :placeholder="placeholder ?? 'steps.step.output'"
    class="w-full"
    :ui="{ base: 'font-mono text-xs' }"
    :aria-describedby="describedby"
    data-testid="value-ref-raw"
  />
  <UPopover v-else v-model:open="open" :content="{ align: 'start' }">
    <UButton
      :id="id"
      color="neutral"
      variant="outline"
      :size="size"
      :icon="icon"
      :label="model ? label : (placeholder ?? t('automations.values.choose'))"
      :disabled="disabled"
      class="w-full justify-start font-normal"
      :class="{ 'text-dimmed': !model }"
      :ui="{ label: 'truncate', leadingIcon: choice?.mayBeMissing || (model && !choice) ? 'text-warning' : 'text-muted' }"
      :aria-describedby="describedby"
      data-testid="value-ref"
    />
    <template #content>
      <AutomationsValueTree :choices="choices" :want="want" :source-label="sourceLabel" @pick="pick" />
    </template>
  </UPopover>
  <p v-if="model && choice?.mayBeMissing" class="mt-1 text-meta text-warning">
    {{ t('automations.values.mayBeMissingHelp') }}
  </p>
</template>
