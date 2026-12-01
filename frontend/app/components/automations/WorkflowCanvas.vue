<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'
import { VueFlow, Handle, Position, useVueFlow, type Connection, type Edge, type Node, type EdgeMouseEvent, type NodeMouseEvent } from '@vue-flow/core'
import '@vue-flow/core/dist/style.css'

const props = defineProps<{
  definition: WorkflowDefinition
  portsOf: (id: string) => string[]
  issues?: ValidationIssue[]
  states?: Record<string, StepItem>
  readonly?: boolean
}>()
const selected = defineModel<string | null>('selected', { default: null })
const selectedEdge = defineModel<number | null>('selectedEdge', { default: null })
const emit = defineEmits<{
  connect: [edge: EdgeDefinition]
  add: [from: string | null, port: string]
  remove: [id: string]
  duplicate: [id: string]
  disconnect: [index: number]
  changeTrigger: []
}>()

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const flowId = useId()
const { fitView, zoomIn, zoomOut } = useVueFlow(flowId)

const width = 240
const graph = computed(() => new WorkflowGraph(props.definition))

const nodes = computed<Node[]>(() => {
  const positions = layoutGraph(graph.value)
  return graph.value.ids.map((id) => {
    const step = graph.value.step(id)!
    const node = catalogue.find(step.type)
    const issues = (props.issues ?? []).filter(i => i.stepId === id)
    const used = new Set(props.definition.edges.filter(e => e.from === id).map(e => e.port ?? 'next'))
    return {
      id,
      type: 'step',
      position: positions.get(id) ?? { x: 0, y: 0 },
      selected: selected.value === id,
      data: {
        label: id === triggerId ? catalogue.nodeName(node, step.type) : catalogue.stepLabel(step, node),
        detail: id === triggerId ? t('automations.trigger') : catalogue.nodeName(node, step.type),
        icon: node?.icon || 'i-lucide-puzzle',
        ports: props.portsOf(id),
        used,
        trigger: id === triggerId,
        errors: issues.filter(i => i.severity === 'error').length,
        warnings: issues.filter(i => i.severity === 'warning').length,
        state: props.states?.[id],
      },
    }
  })
})

const edges = computed<Edge[]>(() => props.definition.edges.map((e, i) => {
  const port = e.port ?? 'next'
  const taken = props.states?.[e.from]?.port === port && props.states?.[e.to] && props.states[e.to]!.state !== 'skipped'
  return {
    id: String(i),
    source: e.from,
    target: e.to,
    sourceHandle: port,
    selected: selectedEdge.value === i,
    label: port === 'next' ? undefined : portLabel(port),
    class: [port === errorPort ? 'edge-error' : '', taken ? 'edge-taken' : ''].join(' '),
  }
}))

function portLabel(port: string) {
  return ['true', 'false', 'default', 'error'].includes(port) ? t(`automations.ports.${port}`) : port
}

function onConnect(c: Connection) {
  if (props.readonly || !c.source || !c.target) return
  emit('connect', { from: c.source, port: c.sourceHandle ?? 'next', to: c.target })
}

function onNodeClick(e: NodeMouseEvent) {
  selected.value = e.node.id
  selectedEdge.value = null
}

function onEdgeClick(e: EdgeMouseEvent) {
  if (props.readonly) return
  selectedEdge.value = Number(e.edge.id)
  selected.value = null
}

const menuTarget = ref<{ node: string } | { edge: number } | null>(null)

function onNodeMenu(e: NodeMouseEvent) {
  menuTarget.value = { node: e.node.id }
  onNodeClick(e)
}

function onEdgeMenu(e: EdgeMouseEvent) {
  menuTarget.value = { edge: Number(e.edge.id) }
  onEdgeClick(e)
}

const viewItems = computed<ContextMenuItem[]>(() => [
  { label: t('automations.canvas.fit'), icon: 'i-lucide-maximize', onSelect: fit },
  { label: t('automations.canvas.zoomIn'), icon: 'i-lucide-zoom-in', onSelect: () => zoomIn() },
  { label: t('automations.canvas.zoomOut'), icon: 'i-lucide-zoom-out', onSelect: () => zoomOut() },
])

const menuItems = computed<ContextMenuItem[][]>(() => {
  const target = menuTarget.value
  if (props.readonly) return [viewItems.value]
  if (target && 'edge' in target) {
    return [[{ label: t('automations.canvas.menu.removeConnection'), icon: 'i-lucide-unlink', color: 'error', onSelect: () => emit('disconnect', target.edge) }]]
  }
  if (target && 'node' in target) {
    const id = target.node
    const ports = props.portsOf(id).filter(p => p !== errorPort)
    const add: ContextMenuItem = ports.length === 1
      ? { label: t('automations.canvas.menu.addAfter'), icon: 'i-lucide-plus', onSelect: () => emit('add', id, ports[0]!) }
      : { label: t('automations.canvas.menu.addAfter'), icon: 'i-lucide-plus', children: ports.map(port => ({ label: portLabel(port), onSelect: () => emit('add', id, port) })) }
    if (id === triggerId) return [[add, { label: t('automations.canvas.menu.changeTrigger'), icon: 'i-lucide-replace', onSelect: () => emit('changeTrigger') }]]
    return [
      [add, { label: t('automations.canvas.menu.duplicate'), icon: 'i-lucide-copy', onSelect: () => emit('duplicate', id) }],
      [{ label: t('automations.canvas.menu.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => emit('remove', id) }],
    ]
  }
  return [[{ label: t('automations.canvas.menu.addStep'), icon: 'i-lucide-plus', onSelect: () => emit('add', null, 'next') }], viewItems.value]
})

function handleTop(index: number, count: number) {
  return `${((index + 1) / (count + 1)) * 100}%`
}

function fit() {
  fitView({ padding: 0.2, maxZoom: 1 })
}

watch(() => graph.value.ids.length, () => setTimeout(fit, 50))
</script>

<template>
  <UContextMenu :items="menuItems" :ui="{ content: 'min-w-48' }" @update:open="(open: boolean) => { if (!open) menuTarget = null }">
    <div class="relative size-full workflow-canvas" data-testid="workflow-canvas" @contextmenu.capture="menuTarget = null">
      <VueFlow
        :id="flowId"
        :nodes="nodes"
        :edges="edges"
        :nodes-draggable="false"
        :nodes-connectable="!readonly"
        :edges-updatable="false"
        :delete-key-code="null"
        :min-zoom="0.25"
        :max-zoom="1.5"
        :default-viewport="{ zoom: 1 }"
        :aria-label="t('automations.canvas.label')"
        @pane-ready="fit"
        @connect="onConnect"
        @node-click="onNodeClick"
        @edge-click="onEdgeClick"
        @node-context-menu="onNodeMenu"
        @edge-context-menu="onEdgeMenu"
        @pane-click="selected = null; selectedEdge = null"
      >
        <template #node-step="{ id, data }">
          <div
            class="rounded-lg border bg-default shadow-xs px-3 py-2.5 text-start"
            :class="[
              selected === id ? 'ring-2 ring-primary border-primary' : data.errors ? 'border-error ring-1 ring-error' : data.warnings ? 'border-warning' : 'border-default',
            ]"
            :style="{ width: `${width}px`, minHeight: `${Math.max(56, data.ports.length * 22 + 12)}px` }"
            :data-testid="`node-${id}`"
          >
            <Handle v-if="!data.trigger" type="target" :position="Position.Left" :connectable="!readonly" class="workflow-handle" />
            <div class="flex items-start gap-2 pe-6">
              <UIcon :name="data.icon" class="size-4 shrink-0 mt-0.5 text-muted" />
              <div class="min-w-0 flex-1">
                <p class="font-medium text-highlighted truncate text-sm">
                  {{ data.label }}
                </p>
                <p class="text-meta text-muted truncate">
                  {{ data.detail }}
                </p>
              </div>
              <UIcon v-if="data.errors" name="i-lucide-circle-alert" class="size-4 shrink-0 text-error" :aria-label="t('automations.issues.errors', data.errors)" />
              <UIcon v-else-if="data.warnings" name="i-lucide-triangle-alert" class="size-4 shrink-0 text-warning" :aria-label="t('automations.issues.warnings', data.warnings)" />
              <UIcon v-if="data.state" :name="stepStatus[data.state.state as StepState].icon" class="size-4 shrink-0" :class="statusText[stepStatus[data.state.state as StepState].color]" :aria-label="t(`automations.stepStates.${data.state.state}`)" />
            </div>
            <template v-for="(port, i) in (data.ports as string[])" :key="port">
              <Handle
                :id="port"
                type="source"
                :position="Position.Right"
                :connectable="!readonly"
                class="workflow-handle"
                :class="{ 'workflow-handle-error': port === errorPort }"
                :style="{ top: handleTop(i, data.ports.length) }"
              />
              <UButton
                v-if="!readonly && selected === id && !data.used.has(port)"
                icon="i-lucide-plus"
                size="xs"
                color="neutral"
                variant="outline"
                :label="port === 'next' ? undefined : portLabel(port)"
                class="nodrag nopan absolute start-full ms-3 -translate-y-1/2 rounded-full"
                :style="{ top: handleTop(i, data.ports.length) }"
                :aria-label="port === 'next' ? t('automations.addAfter') : t('automations.addAfterPort', { port: portLabel(port) })"
                :data-testid="`add-after-${id}-${port}`"
                @click.stop="emit('add', id, port)"
              />
            </template>
          </div>
        </template>
      </VueFlow>

      <div class="absolute bottom-3 start-3 flex gap-1 bg-default border border-default rounded-md p-0.5 shadow-xs">
        <UTooltip :text="t('automations.canvas.zoomIn')">
          <UButton icon="i-lucide-zoom-in" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.zoomIn')" @click="zoomIn()" />
        </UTooltip>
        <UTooltip :text="t('automations.canvas.zoomOut')">
          <UButton icon="i-lucide-zoom-out" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.zoomOut')" @click="zoomOut()" />
        </UTooltip>
        <UTooltip :text="t('automations.canvas.fit')">
          <UButton icon="i-lucide-maximize" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.fit')" @click="fit()" />
        </UTooltip>
      </div>
    </div>
  </UContextMenu>
</template>

<style>
.workflow-canvas {
  background-image: radial-gradient(var(--ui-border) 1px, transparent 1px);
  background-size: 16px 16px;
}
.workflow-canvas .vue-flow__node-step {
  padding: 0;
  border: 0;
  background: transparent;
}
.workflow-canvas .vue-flow__edge-path,
.workflow-canvas .vue-flow__connection-path {
  stroke: var(--ui-border-accented);
  stroke-width: 1.5;
}
.workflow-canvas .vue-flow__edge.selected .vue-flow__edge-path {
  stroke: var(--ui-primary);
  stroke-width: 2;
}
.workflow-canvas .vue-flow__edge.edge-error .vue-flow__edge-path {
  stroke-dasharray: 4 3;
}
.workflow-canvas .vue-flow__edge.edge-taken .vue-flow__edge-path {
  stroke: var(--ui-text-highlighted);
  stroke-width: 2;
}
.workflow-canvas .vue-flow__edge-textbg {
  fill: var(--ui-bg);
}
.workflow-canvas .vue-flow__edge-text {
  fill: var(--ui-text-muted);
  font-size: 11px;
}
.workflow-canvas .workflow-handle {
  width: 10px;
  height: 10px;
  background: var(--ui-bg);
  border: 1.5px solid var(--ui-border-accented);
  border-radius: 9999px;
}
.workflow-canvas .workflow-handle-error {
  border-color: var(--ui-error);
}
</style>
