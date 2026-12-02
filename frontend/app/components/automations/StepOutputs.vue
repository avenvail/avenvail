<script setup lang="ts">
const props = defineProps<{ node: NodeItem | undefined, stepId: string, outputs: NodeOutput[], testStep?: StepItem, testHistory: HistoryItem[], detailed?: boolean }>()
const { t, te } = useI18n()
const catalogue = useWorkflowNodes()
const toast = useToast()

const latest = computed(() => props.testHistory.at(-1))
const values = computed(() => (latest.value?.outputs && typeof latest.value.outputs === 'object' ? latest.value.outputs : {}) as Record<string, unknown>)

function label(output: NodeOutput) {
  const own = catalogue.outputLabel(props.node, output)
  if (own) return own
  const key = `automations.fields.${output.name}`
  return te(key) ? t(key) : humanizeKey(output.name)
}

function format(value: unknown) {
  if (value === undefined) return null
  if (value === null) return t('automations.outputs.empty')
  if (typeof value === 'object' && !Array.isArray(value) && 'name' in value && typeof (value as { name: unknown }).name === 'string') return (value as { name: string }).name
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}

function reference(output: NodeOutput) {
  return `steps.${props.stepId}.${output.name}`
}

async function copy(output: NodeOutput) {
  const text = `{{ ${reference(output)} }}`
  try {
    await navigator.clipboard.writeText(text)
    toast.add({ title: t('automations.outputs.copied'), description: text, color: 'success', icon: 'i-lucide-copy' })
  }
  catch {
    toast.add({ title: t('automations.outputs.copyError'), description: text, color: 'warning', icon: 'i-lucide-clipboard-x' })
  }
}
</script>

<template>
  <div class="space-y-3" data-testid="step-outputs">
    <div v-if="testStep && !detailed" class="space-y-1.5 text-sm" data-testid="step-test-result">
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
    <p v-if="detailed && latest" class="flex items-center gap-1.5 text-sm text-muted">
      <UIcon name="i-lucide-flask-conical" class="size-4 shrink-0" />
      {{ t('automations.outputs.fromTest') }}
    </p>
    <p v-if="!outputs.length" class="text-sm text-muted">
      {{ t('automations.outputs.none') }}
    </p>
    <dl v-else class="divide-y divide-default">
      <div v-for="output in outputs" :key="output.name" :class="detailed ? 'py-3 first:pt-0 last:pb-0' : 'py-2 first:pt-0 last:pb-0'" :data-testid="`output-${output.name}`">
        <dt class="flex items-baseline gap-2 min-w-0">
          <span class="text-sm font-medium text-highlighted">{{ label(output) }}</span>
          <span class="text-meta text-dimmed">{{ t(`automations.values.types.${output.type}`) }}</span>
          <span v-if="detailed && output.mayBeEmpty" class="text-meta text-dimmed">· {{ t('automations.outputs.mayBeEmpty') }}</span>
          <span v-if="!detailed" class="ms-auto font-mono text-xs text-dimmed truncate" :title="reference(output)">{{ output.name }}</span>
          <UButton
            v-else
            size="xs"
            color="neutral"
            variant="ghost"
            trailing-icon="i-lucide-copy"
            class="ms-auto font-mono font-normal text-dimmed min-w-0"
            :ui="{ label: 'truncate' }"
            :label="reference(output)"
            :aria-label="t('automations.outputs.copy', { ref: reference(output) })"
            data-testid="output-copy"
            @click="copy(output)"
          />
        </dt>
        <dd v-if="catalogue.outputDescription(node, output)" class="text-meta text-muted mt-0.5" :class="{ 'max-w-prose': detailed }">
          {{ catalogue.outputDescription(node, output) }}
        </dd>
        <dd v-if="detailed && output.example && !(latest && format(values[output.name]) !== null)" class="mt-1 text-meta text-dimmed">
          {{ t('automations.outputs.example', { value: output.example }) }}
        </dd>
        <dd v-if="latest && !output.sensitive && format(values[output.name]) !== null" class="mt-1 flex items-start gap-1.5 text-meta" data-testid="output-test-value">
          <span class="shrink-0 text-dimmed">{{ t('automations.outputs.testValue') }}</span>
          <span class="min-w-0 font-mono text-xs text-default break-all line-clamp-3">{{ format(values[output.name]) }}</span>
        </dd>
      </div>
    </dl>
  </div>
</template>
