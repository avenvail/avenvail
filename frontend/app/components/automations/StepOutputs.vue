<script setup lang="ts">
const props = defineProps<{ node: NodeItem | undefined, stepId: string, outputs: NodeOutput[], testStep?: StepItem, testHistory: HistoryItem[] }>()
const { t, te } = useI18n()
const catalogue = useWorkflowNodes()

const latest = computed(() => props.testHistory.at(-1))
const values = computed(() => (latest.value?.outputs && typeof latest.value.outputs === 'object' ? latest.value.outputs : {}) as Record<string, unknown>)

function label(output: NodeOutput) {
  const own = catalogue.outputLabel(props.node, output)
  if (own) return own
  const key = `automations.fields.${output.name}`
  return te(key) ? t(key) : output.name
}

function format(value: unknown) {
  if (value === undefined) return null
  if (value === null) return t('automations.outputs.empty')
  if (typeof value === 'object' && !Array.isArray(value) && 'name' in value && typeof (value as { name: unknown }).name === 'string') return (value as { name: string }).name
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}
</script>

<template>
  <div class="space-y-3" data-testid="step-outputs">
    <div v-if="testStep" class="space-y-1.5 text-sm" data-testid="step-test-result">
      <p class="flex items-center gap-1.5 text-muted">
        <UIcon name="i-lucide-flask-conical" class="size-4 shrink-0" />
        <span>{{ t('automations.test.stepResult', { state: t(`automations.stepStates.${testStep.state}`) }) }}</span>
      </p>
      <template v-for="(entry, i) in testHistory" :key="i">
        <p v-if="entry.errorMessage" class="text-error">
          {{ entry.errorMessage }}
        </p>
        <p v-if="entry.log" class="whitespace-pre-wrap text-muted text-meta">
          {{ entry.log }}
        </p>
      </template>
    </div>
    <p v-if="!outputs.length" class="text-sm text-muted">
      {{ t('automations.outputs.none') }}
    </p>
    <dl v-else class="divide-y divide-default">
      <div v-for="output in outputs" :key="output.name" class="py-2 first:pt-0 last:pb-0" :data-testid="`output-${output.name}`">
        <dt class="flex items-baseline gap-2">
          <span class="text-sm font-medium text-highlighted">{{ label(output) }}</span>
          <span class="text-meta text-dimmed">{{ t(`automations.values.types.${output.type}`) }}</span>
          <span class="ms-auto font-mono text-xs text-dimmed truncate" :title="`steps.${stepId}.${output.name}`">{{ output.name }}</span>
        </dt>
        <dd v-if="catalogue.outputDescription(node, output)" class="text-meta text-muted mt-0.5">
          {{ catalogue.outputDescription(node, output) }}
        </dd>
        <dd v-if="latest && !output.sensitive && format(values[output.name]) !== null" class="mt-1 flex items-start gap-1.5 text-meta" data-testid="output-test-value">
          <span class="shrink-0 text-dimmed">{{ t('automations.outputs.testValue') }}</span>
          <span class="min-w-0 font-mono text-xs text-default break-all line-clamp-3">{{ format(values[output.name]) }}</span>
        </dd>
      </div>
    </dl>
  </div>
</template>
