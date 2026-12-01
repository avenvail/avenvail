<script setup lang="ts">
const props = defineProps<{ node: NodeItem | undefined, testStep?: StepItem, testHistory: HistoryItem[], readonly?: boolean }>()
const emit = defineEmits<{ test: [] }>()
const { t, n } = useI18n()

const latest = computed(() => props.testHistory.at(-1))
const outputs = computed(() => (latest.value?.outputs && typeof latest.value.outputs === 'object' ? latest.value.outputs : {}) as Record<string, unknown>)
const ai = computed(() => outputs.value.ai as { model?: string, inputTokens?: number | null, outputTokens?: number | null, requests?: number } | undefined)

const duration = computed(() => {
  const start = props.testStep?.startedAt
  const end = props.testStep?.completedAt
  if (!start || !end) return null
  const ms = Math.max(0, new Date(end).getTime() - new Date(start).getTime())
  return ms < 1000 ? t('automations.stepTest.ms', { n: ms }) : t('automations.stepTest.seconds', { n: n(ms / 1000, { maximumFractionDigits: 1 }) })
})

const facts = computed(() => {
  const list: { label: string, value: string }[] = []
  if (props.testStep) list.push({ label: t('automations.stepTest.state'), value: t(`automations.stepStates.${props.testStep.state}`) })
  if (duration.value) list.push({ label: t('automations.stepTest.duration'), value: duration.value })
  if (ai.value?.model) list.push({ label: t('automations.stepTest.model'), value: ai.value.model })
  if (ai.value && (ai.value.inputTokens != null || ai.value.outputTokens != null)) {
    list.push({ label: t('automations.stepTest.usage'), value: t('automations.stepTest.tokens', { input: n(ai.value.inputTokens ?? 0), output: n(ai.value.outputTokens ?? 0) }) })
  }
  else if (ai.value) list.push({ label: t('automations.stepTest.usage'), value: t('automations.stepTest.usageUnknown') })
  return list
})
</script>

<template>
  <div class="space-y-3" data-testid="step-test">
    <dl v-if="facts.length" class="grid grid-cols-2 sm:grid-cols-4 gap-3">
      <div v-for="f in facts" :key="f.label" class="space-y-0.5 min-w-0">
        <dt class="text-xs text-muted">
          {{ f.label }}
        </dt>
        <dd class="text-sm text-highlighted truncate" :title="f.value">
          {{ f.value }}
        </dd>
      </div>
    </dl>
    <p v-if="latest?.errorMessage" class="text-sm text-error">
      {{ latest.errorMessage }}
    </p>
    <p class="text-sm text-muted">
      {{ testStep ? t('automations.stepTest.fromRun') : t('automations.stepTest.none') }}
    </p>
    <p v-if="node?.externalProcessing" class="text-meta text-muted flex items-start gap-1.5">
      <UIcon name="i-lucide-shield-check" class="size-3.5 shrink-0 mt-0.5" />
      {{ t('automations.stepTest.consent') }}
    </p>
    <div class="flex flex-wrap items-center gap-2">
      <UButton v-if="!readonly" icon="i-lucide-flask-conical" color="neutral" variant="outline" size="sm" :label="t('automations.stepTest.run')" data-testid="step-test-run" @click="emit('test')" />
      <span class="text-meta text-dimmed">{{ t('automations.stepTest.single') }}</span>
    </div>
  </div>
</template>
