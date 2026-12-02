<script setup lang="ts">
const props = defineProps<{
  definition: WorkflowDefinition
  portsOf: (id: string) => string[]
  issues?: ValidationIssue[]
  states?: Record<string, StepItem>
  readonly?: boolean
  strict?: boolean
}>()
const selected = defineModel<string | null>('selected', { default: null })
const emit = defineEmits<{
  connect: [edge: EdgeDefinition]
  disconnect: [index: number]
  add: [from: string, port: string]
}>()

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const graph = computed(() => new WorkflowGraph(props.definition))

function label(id: string) {
  const step = graph.value.step(id)
  if (!step) return id
  return id === triggerId ? t('automations.triggerNamed', { name: catalogue.nodeName(catalogue.find(step.type), step.type) }) : catalogue.stepLabel(step)
}

function portLabel(port: string) {
  return ['true', 'false', 'default', 'error', 'yes', 'no', 'unsure', 'no-text'].includes(port) ? t(`automations.ports.${port}`) : port
}

const rows = computed(() => graph.value.ordered().map((id) => {
  const issues = (props.issues ?? []).filter(i => i.stepId === id)
  const ports = props.portsOf(id).map(port => ({
    port,
    edges: props.definition.edges.map((e, index) => ({ e, index })).filter(({ e }) => e.from === id && (e.port ?? 'next') === port),
    targets: graph.value.ids.filter(to => to !== triggerId && !graph.value.wouldCycle(id, to)
      && !props.definition.edges.some(e => e.from === id && (e.port ?? 'next') === port && e.to === to))
      .map(to => ({ label: label(to), value: to })),
  }))
  return {
    id,
    errors: issues.filter(i => i.severity === 'error' && i.code !== 'setting_required').length,
    incomplete: issues.some(i => i.code === 'setting_required'),
    warnings: issues.filter(i => i.severity === 'warning').length,
    state: props.states?.[id],
    ports,
  }
}))
</script>

<template>
  <ol class="space-y-2" :aria-label="t('automations.outline.label')" data-testid="workflow-outline">
    <li v-for="row in rows" :key="row.id" class="border border-default rounded-md" :class="{ 'ring-2 ring-primary': selected === row.id }" :data-testid="`outline-${row.id}`">
      <button
        type="button"
        class="w-full flex items-center gap-2 px-3 py-2 text-start rounded-t-md hover:bg-elevated focus-visible:outline-2 focus-visible:outline-primary"
        :aria-current="selected === row.id ? 'true' : undefined"
        @click="selected = row.id"
      >
        <span class="flex-1 min-w-0 truncate font-medium text-highlighted text-sm">{{ label(row.id) }}</span>
        <span v-if="row.incomplete" class="text-meta italic" :class="strict ? 'text-error' : 'text-muted'">{{ t('automations.summary.notConfigured') }}</span>
        <UIcon v-if="row.errors" name="i-lucide-circle-alert" class="size-4 text-error" />
        <span v-if="row.errors" class="sr-only">{{ t('automations.issues.errors', row.errors) }}</span>
        <UIcon v-if="!row.errors && row.warnings" name="i-lucide-triangle-alert" class="size-4 text-warning" />
        <span v-if="!row.errors && row.warnings" class="sr-only">{{ t('automations.issues.warnings', row.warnings) }}</span>
        <template v-if="row.state">
          <UIcon :name="stepStatus[row.state.state].icon" class="size-4" :class="statusText[stepStatus[row.state.state].color]" />
          <span class="text-meta text-muted">{{ t(`automations.stepStates.${row.state.state}`) }}</span>
        </template>
      </button>
      <ul v-if="row.ports.length" class="border-t border-default px-3 py-1.5 space-y-1">
        <li v-for="p in row.ports" :key="p.port" class="flex flex-wrap items-center gap-1 text-sm">
          <span class="text-muted me-1">{{ p.port === 'next' ? t('automations.outline.then') : t('automations.outline.when', { port: portLabel(p.port) }) }}</span>
          <span v-for="{ e, index } in p.edges" :key="index" class="inline-flex items-center gap-0.5 rounded-md bg-elevated ps-2 pe-0.5">
            <span>{{ label(e.to) }}</span>
            <UButton
              v-if="!readonly"
              icon="i-lucide-x"
              size="xs"
              color="neutral"
              variant="ghost"
              :aria-label="t('automations.outline.disconnect', { from: label(row.id), to: label(e.to) })"
              @click="emit('disconnect', index)"
            />
          </span>
          <span v-if="!p.edges.length && readonly" class="text-dimmed">{{ t('automations.outline.nothing') }}</span>
          <template v-if="!readonly">
            <UButton
              icon="i-lucide-plus"
              size="xs"
              color="neutral"
              variant="ghost"
              :label="t('automations.outline.addStep')"
              :aria-label="t('automations.outline.addStepAfter', { name: label(row.id), port: portLabel(p.port) })"
              @click="emit('add', row.id, p.port)"
            />
            <USelectMenu
              v-if="p.targets.length"
              :items="p.targets"
              value-key="value"
              size="xs"
              variant="ghost"
              :search-input="false"
              :placeholder="t('automations.outline.connect')"
              :aria-label="t('automations.outline.connectFrom', { name: label(row.id), port: portLabel(p.port) })"
              :model-value="undefined"
              class="w-auto"
              @update:model-value="(to: string) => emit('connect', { from: row.id, port: p.port, to })"
            />
          </template>
        </li>
      </ul>
    </li>
  </ol>
</template>
