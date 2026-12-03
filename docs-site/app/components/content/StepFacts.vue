<script setup lang="ts">
import steps from '~~/data/steps.json'

interface StepFacts {
  workflowKinds: string[] | null
  connection: string | null
  internalMutation: boolean
  externalMutation: boolean
  dataTransmitted: 'none' | 'metadata' | 'text' | 'file-content'
  mayCost: boolean
  retrySafety: 'safe' | 'keyed' | 'unsafe'
  timeoutSeconds: number
  maxAttempts: number
}

const props = defineProps<{ type: string }>()
const catalog = steps as Record<string, StepFacts>
const step = computed(() => catalog[props.type.includes('@') ? props.type : `${props.type}@1`])
if (!step.value) throw new Error(`Unknown step type: ${props.type}`)

const kinds: Record<string, string> = { library: 'Library workflows', intake: 'Intake workflows' }
const connections: Record<string, string> = {
  'ai.decide': 'An [AI connection](/connections/ai-providers)',
  'ai.chat': 'An [AI connection](/connections/ai-providers)',
  'ai.extract': 'An [AI connection](/connections/ai-providers)',
  'notify': 'A notification [connection](/connections), such as a Discord webhook',
  'http': 'A webhook [connection](/connections)'
}
const data: Record<string, string> = {
  'metadata': 'File details and values you choose',
  'text': 'Text',
  'file-content': 'The file\'s content'
}

function duration(seconds: number) {
  return seconds % 60 === 0 ? `${seconds / 60} minute${seconds === 60 ? '' : 's'}` : `${seconds} seconds`
}

const rows = computed(() => {
  const s = step.value
  if (!s) return []
  const changes = [s.internalMutation && 'Your library', s.externalMutation && 'Something outside Avenvail'].filter(Boolean).join(', ')
  const retries = {
    safe: `Up to ${s.maxAttempts} attempts`,
    keyed: 'Retried only when the receiver ignores [repeated deliveries](/connections#repeated-deliveries)',
    unsafe: 'Not retried once it started sending; the run [asks you](/automations/runs#steps-that-need-confirmation)'
  }[s.retrySafety]
  return [
    { label: 'Works in', value: s.workflowKinds ? s.workflowKinds.map(k => kinds[k] ?? k).join(', ') : 'Library and intake workflows' },
    { label: 'Changes', value: changes || 'Nothing; it only produces values' },
    s.connection && { label: 'Needs', value: connections[s.connection] ?? 'A connection' },
    s.dataTransmitted !== 'none' && { label: 'Sends out', value: data[s.dataTransmitted] },
    s.mayCost && { label: 'Cost', value: 'The provider may charge for each request' },
    { label: 'Retries', value: retries },
    { label: 'Time limit', value: `${duration(s.timeoutSeconds)} per attempt` }
  ].filter((r): r is { label: string, value: string } => !!r)
})

function parts(value: string) {
  return value.split(/(\[[^\]]+\]\([^)]+\))/).map((part) => {
    const link = part.match(/^\[([^\]]+)\]\(([^)]+)\)$/)
    return link ? { text: link[1], to: link[2] } : { text: part }
  })
}
</script>

<template>
  <dl class="my-5 grid max-w-(--docs-prose-width) grid-cols-[max-content_minmax(0,1fr)] gap-x-6 gap-y-1.5 rounded-md border border-default px-4 py-3 text-sm">
    <template v-for="row in rows" :key="row.label">
      <dt class="text-muted">
        {{ row.label }}
      </dt>
      <dd class="text-default text-pretty">
        <template v-for="(part, i) in parts(row.value)" :key="i">
          <NuxtLink v-if="part.to" :to="part.to" class="text-primary underline-offset-4 hover:underline focus-visible:underline">{{ part.text }}</NuxtLink>
          <template v-else>{{ part.text }}</template>
        </template>
      </dd>
    </template>
  </dl>
</template>
