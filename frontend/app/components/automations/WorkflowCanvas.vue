<script setup lang="ts">
import type { ContextMenuItem } from '@nuxt/ui'
import { VueFlow, Handle, Position, useVueFlow, type Connection, type Edge, type Node, type EdgeMouseEvent, type NodeMouseEvent, type NodeDragEvent, type OnConnectStartParams, type ViewportTransform } from '@vue-flow/core'
import '@vue-flow/core/dist/style.css'

type Point = { x: number, y: number }

const props = defineProps<{
  definition: WorkflowDefinition
  portsOf: (id: string) => string[]
  positions?: Record<string, Point>
  issues?: ValidationIssue[]
  states?: Record<string, StepItem>
  readonly?: boolean
  viewportKey?: string
  strict?: boolean
}>()
const selected = defineModel<string | null>('selected', { default: null })
const selectedEdge = defineModel<number | null>('selectedEdge', { default: null })
const emit = defineEmits<{
  connect: [edge: EdgeDefinition]
  add: [from: string | null, port: string, position?: Point, anchor?: Point]
  insert: [index: number, anchor?: Point]
  remove: [id: string]
  duplicate: [id: string]
  disconnect: [index: number]
  changeTrigger: []
  move: [id: string, position: Point]
  arrange: []
  configure: [id: string]
}>()

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const { summarize } = useStepSummary()
const flowId = useId()
const { fitView, zoomIn, zoomOut, zoomTo, viewport, setViewport, setCenter, screenToFlowCoordinate, findNode, dimensions } = useVueFlow(flowId)

const graph = computed(() => new WorkflowGraph(props.definition))
const auto = computed(() => layoutGraph(graph.value))
const hoveredNode = ref<string | null>(null)
const hoveredEdge = ref<string | null>(null)
provide('workflow-hovered-edge', hoveredEdge)

function sourceLabel(source: string) {
  return source === triggerId ? t('automations.trigger') : catalogue.stepLabel(graph.value.step(source))
}

function nodeHeight(ports: number) {
  return Math.max(60, ports * 24 + 12)
}

const nodes = computed<Node[]>(() => graph.value.ids.map((id) => {
  const step = graph.value.step(id)!
  const node = catalogue.find(step.type)
  const issues = (props.issues ?? []).filter(i => i.stepId === id)
  const errors = issues.filter(i => i.severity === 'error')
  const incomplete = errors.some(i => i.code === 'setting_required')
  const used = new Set(props.definition.edges.filter(e => e.from === id).map(e => e.port ?? 'next'))
  const ports = props.portsOf(id)
  const name = id === triggerId ? catalogue.nodeName(node, step.type) : catalogue.stepLabel(step, node)
  const summary = incomplete ? '' : summarize(step, sourceLabel)
  return {
    id,
    type: 'step',
    position: props.positions?.[id] ?? auto.value.get(id) ?? { x: 0, y: 0 },
    selected: selected.value === id,
    draggable: !props.readonly,
    data: {
      label: name,
      summary,
      incomplete,
      icon: node?.icon || 'i-lucide-puzzle',
      ports,
      branching: ports.length > 1 || ports[0] !== 'next',
      used,
      trigger: id === triggerId,
      errors: errors.length - (incomplete ? errors.filter(i => i.code === 'setting_required').length : 0),
      warnings: issues.filter(i => i.severity === 'warning').length,
      state: props.states?.[id],
    },
  }
}))

const edges = computed<Edge[]>(() => props.definition.edges.map((e, i) => {
  const port = e.port ?? 'next'
  const taken = props.states?.[e.from]?.port === port && props.states?.[e.to] && props.states[e.to]!.state !== 'skipped'
  return {
    id: String(i),
    type: 'workflow',
    source: e.from,
    target: e.to,
    sourceHandle: port,
    selected: selectedEdge.value === i,
    class: [port === errorPort ? 'edge-error' : '', taken ? 'edge-taken' : ''].join(' '),
    data: { insertable: !props.readonly },
  }
}))

function portLabel(port: string) {
  return ['true', 'false', 'default', 'error', 'yes', 'no', 'unsure', 'no-text'].includes(port) ? t(`automations.ports.${port}`) : port
}

let connecting: { from: string, port: string, x: number, y: number, done: boolean } | null = null

function onConnectStart(params: { event?: MouseEvent | TouchEvent } & OnConnectStartParams) {
  if (props.readonly || params.handleType !== 'source' || !params.nodeId) return
  const point = pointer(params.event)
  connecting = { from: params.nodeId, port: params.handleId ?? 'next', x: point.x, y: point.y, done: false }
}

function onConnect(c: Connection) {
  if (connecting) connecting.done = true
  if (props.readonly || !c.source || !c.target) return
  emit('connect', { from: c.source, port: c.sourceHandle ?? 'next', to: c.target })
}

function onConnectEnd(event?: MouseEvent | TouchEvent) {
  const start = connecting
  connecting = null
  if (!start || start.done) return
  const point = pointer(event)
  const target = (event?.target as Element | null) ?? null
  if (Math.hypot(point.x - start.x, point.y - start.y) < 6) {
    emit('add', start.from, start.port, undefined, point)
    return
  }
  if (target?.closest('.vue-flow__node')) return
  const flow = screenToFlowCoordinate(point)
  emit('add', start.from, start.port, { x: flow.x, y: flow.y - nodeHeight(1) / 2 }, point)
}

function pointer(event?: MouseEvent | TouchEvent): Point {
  if (!event) return { x: 0, y: 0 }
  if ('changedTouches' in event) return { x: event.changedTouches[0]?.clientX ?? 0, y: event.changedTouches[0]?.clientY ?? 0 }
  return { x: event.clientX, y: event.clientY }
}

function anchorOf(e: MouseEvent): Point {
  const rect = (e.currentTarget as Element).getBoundingClientRect()
  return { x: rect.right, y: rect.top + rect.height / 2 }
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

function onDragStop(e: NodeDragEvent) {
  for (const node of e.nodes) emit('move', node.id, { x: Math.round(node.position.x), y: Math.round(node.position.y) })
}

const menuTarget = ref<{ node: string } | { edge: number } | { pane: Point } | null>(null)

function onNodeMenu(e: NodeMouseEvent) {
  menuTarget.value = { node: e.node.id }
  onNodeClick(e)
}

function onEdgeMenu(e: EdgeMouseEvent) {
  menuTarget.value = { edge: Number(e.edge.id) }
  onEdgeClick(e)
}

function onPaneMenu(e: MouseEvent) {
  const flow = screenToFlowCoordinate({ x: e.clientX, y: e.clientY })
  menuTarget.value = { pane: flow }
}

const viewItems = computed<ContextMenuItem[]>(() => [
  { label: t('automations.canvas.fit'), icon: 'i-lucide-maximize', onSelect: fit },
  { label: t('automations.canvas.zoomIn'), icon: 'i-lucide-zoom-in', onSelect: () => zoomIn() },
  { label: t('automations.canvas.zoomOut'), icon: 'i-lucide-zoom-out', onSelect: () => zoomOut() },
])

function addItem(id: string): ContextMenuItem {
  const ports = props.portsOf(id).filter(p => p !== errorPort)
  return ports.length === 1
    ? { label: t('automations.canvas.menu.addAfter'), icon: 'i-lucide-plus', onSelect: () => emit('add', id, ports[0]!) }
    : { label: t('automations.canvas.menu.addAfter'), icon: 'i-lucide-plus', children: ports.map(port => ({ label: portLabel(port), onSelect: () => emit('add', id, port) })) }
}

const menuItems = computed<ContextMenuItem[][]>(() => {
  const target = menuTarget.value
  if (props.readonly) return [viewItems.value]
  if (target && 'edge' in target) {
    return [
      [{ label: t('automations.canvas.insert'), icon: 'i-lucide-plus', onSelect: () => emit('insert', target.edge) }],
      [{ label: t('automations.canvas.menu.removeConnection'), icon: 'i-lucide-unlink', color: 'error', onSelect: () => emit('disconnect', target.edge) }],
    ]
  }
  if (target && 'node' in target) {
    const id = target.node
    if (id === triggerId) return [[addItem(id), { label: t('automations.canvas.menu.changeTrigger'), icon: 'i-lucide-replace', onSelect: () => emit('changeTrigger') }]]
    return [
      [addItem(id), { label: t('automations.canvas.menu.duplicate'), icon: 'i-lucide-copy', onSelect: () => emit('duplicate', id) }],
      [{ label: t('automations.canvas.menu.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => emit('remove', id) }],
    ]
  }
  const at = target && 'pane' in target ? target.pane : undefined
  return [
    [{ label: t('automations.canvas.menu.addStep'), icon: 'i-lucide-plus', onSelect: () => emit('add', null, 'next', at) }],
    [{ label: t('automations.canvas.menu.tidy'), icon: 'i-lucide-layout-grid', onSelect: arrange }, ...viewItems.value],
  ]
})

function handleTop(index: number, count: number) {
  return `${((index + 1) / (count + 1)) * 100}%`
}

function fit() {
  fitView({ padding: 0.08, minZoom: 0.5, maxZoom: 1 })
}

function arrange() {
  emit('arrange')
  setTimeout(fit, 50)
}

const storageKey = computed(() => props.viewportKey ? `avenvail:workflow-viewport:${props.viewportKey}` : null)

function onPaneReady() {
  const key = storageKey.value
  let saved: ViewportTransform | null = null
  try {
    saved = key ? JSON.parse(localStorage.getItem(key) ?? 'null') : null
  }
  catch {
    saved = null
  }
  if (saved && Number.isFinite(saved.zoom)) setViewport(saved)
  else fit()
}

let viewportTimer: ReturnType<typeof setTimeout> | undefined
watch(viewport, (value) => {
  const key = storageKey.value
  if (!key) return
  clearTimeout(viewportTimer)
  viewportTimer = setTimeout(() => {
    try {
      localStorage.setItem(key, JSON.stringify({ x: value.x, y: value.y, zoom: value.zoom }))
    }
    catch {}
  }, 300)
}, { deep: true })

const zoomPercent = computed(() => Math.round(viewport.value.zoom * 100))

function reveal(id: string) {
  const node = findNode(id)
  if (!node) return
  const { x, y, zoom } = viewport.value
  const left = node.position.x * zoom + x
  const top = node.position.y * zoom + y
  const width = (node.dimensions.width || 240) * zoom
  const height = (node.dimensions.height || 60) * zoom
  const margin = 40
  const trailing = 72
  if (left >= margin && top >= margin && left + width <= dimensions.value.width - trailing && top + height <= dimensions.value.height - margin) return
  if (width + margin + trailing > dimensions.value.width || height + margin * 2 > dimensions.value.height) {
    center(id)
    return
  }
  const dx = left < margin ? margin - left : Math.min(0, dimensions.value.width - trailing - (left + width))
  const dy = top < margin ? margin - top : Math.min(0, dimensions.value.height - margin - (top + height))
  setViewport({ x: x + dx, y: y + dy, zoom }, { duration: 200 })
}

function center(id: string) {
  const node = findNode(id)
  if (!node) return
  setCenter(node.position.x + (node.dimensions.width || 240) / 2, node.position.y + (node.dimensions.height || 60) / 2, { zoom: viewport.value.zoom, duration: 200 })
}

defineExpose({ fit, reveal, center })
</script>

<template>
  <UContextMenu :items="menuItems" :ui="{ content: 'min-w-48' }" @update:open="(open: boolean) => { if (!open) menuTarget = null }">
    <div class="relative size-full workflow-canvas" data-testid="workflow-canvas" @contextmenu.capture="menuTarget = null">
      <VueFlow
        :id="flowId"
        :nodes="nodes"
        :edges="edges"
        :nodes-draggable="!readonly"
        :nodes-connectable="!readonly"
        :edges-updatable="false"
        :connect-on-click="false"
        :delete-key-code="null"
        :min-zoom="0.25"
        :max-zoom="1.5"
        :default-viewport="{ zoom: 1 }"
        :aria-label="t('automations.canvas.label')"
        @pane-ready="onPaneReady"
        @connect-start="onConnectStart"
        @connect="onConnect"
        @connect-end="onConnectEnd"
        @node-click="onNodeClick"
        @node-double-click="(e: NodeMouseEvent) => emit('configure', e.node.id)"
        @node-drag-stop="onDragStop"
        @node-mouse-enter="(e: NodeMouseEvent) => hoveredNode = e.node.id"
        @node-mouse-leave="hoveredNode = null"
        @edge-click="onEdgeClick"
        @edge-mouse-enter="(e: EdgeMouseEvent) => hoveredEdge = e.edge.id"
        @edge-mouse-leave="hoveredEdge = null"
        @node-context-menu="onNodeMenu"
        @edge-context-menu="onEdgeMenu"
        @pane-context-menu="onPaneMenu"
        @pane-click="selected = null; selectedEdge = null"
      >
        <template #edge-workflow="edge">
          <AutomationsWorkflowEdge v-bind="edge" @insert="(id: string, e: MouseEvent) => emit('insert', Number(id), anchorOf(e))" />
        </template>
        <template #node-step="{ id, data }">
          <div
            class="workflow-node relative rounded-lg border bg-default shadow-sm px-3 py-2.5 text-start"
            :class="selected === id ? 'border-primary' : data.errors || (strict && data.incomplete) ? 'border-error' : 'border-default'"
            :style="{ width: '240px', minHeight: `${nodeHeight(data.ports.length)}px` }"
            :data-testid="`node-${id}`"
          >
            <Handle v-if="!data.trigger" type="target" :position="Position.Left" :connectable="!readonly" class="workflow-handle" />
            <div class="flex items-start gap-2" :class="data.branching ? 'pe-14' : 'pe-1'">
              <UIcon :name="data.icon" class="size-4 shrink-0 mt-0.5 text-muted" />
              <div class="min-w-0 flex-1">
                <p class="font-medium text-highlighted truncate text-sm">
                  {{ data.label }}
                </p>
                <p v-if="data.incomplete" class="text-meta italic truncate" :class="strict ? 'text-error' : 'text-muted'" data-testid="node-not-configured">
                  {{ t('automations.summary.notConfigured') }}
                </p>
                <p v-else-if="data.summary" class="text-meta text-muted truncate" :title="data.summary" data-testid="node-summary">
                  {{ data.summary }}
                </p>
              </div>
              <UIcon v-if="data.errors" name="i-lucide-circle-alert" class="size-4 shrink-0 text-error" :aria-label="t('automations.issues.errors', data.errors)" />
              <UIcon v-else-if="data.warnings" name="i-lucide-triangle-alert" class="size-4 shrink-0 text-warning" :aria-label="t('automations.issues.warnings', data.warnings)" />
              <UIcon v-if="data.state" :name="stepStatus[data.state.state as StepState].icon" class="size-4 shrink-0" :class="statusText[stepStatus[data.state.state as StepState].color]" :aria-label="t(`automations.stepStates.${data.state.state}`)" />
            </div>
            <template v-for="(port, i) in (data.ports as string[])" :key="port">
              <span
                v-if="data.branching"
                class="absolute end-3 -translate-y-1/2 text-meta text-muted pointer-events-none"
                :class="{ 'text-error': port === errorPort }"
                :style="{ top: handleTop(i, data.ports.length) }"
              >{{ portLabel(port) }}</span>
              <Handle
                :id="port"
                type="source"
                :position="Position.Right"
                :connectable="!readonly"
                class="workflow-handle"
                :class="{ 'workflow-handle-error': port === errorPort }"
                :style="{ top: handleTop(i, data.ports.length) }"
                :title="readonly ? undefined : port === 'next' ? t('automations.addAfter') : t('automations.addAfterPort', { port: portLabel(port) })"
              />
              <UButton
                v-if="!readonly && (selected === id || hoveredNode === id) && !data.used.has(port)"
                icon="i-lucide-plus"
                size="xs"
                color="neutral"
                variant="outline"
                class="nodrag nopan absolute start-full ms-3 -translate-y-1/2 rounded-full bg-default"
                :style="{ top: handleTop(i, data.ports.length) }"
                :aria-label="port === 'next' ? t('automations.addAfter') : t('automations.addAfterPort', { port: portLabel(port) })"
                :data-testid="`add-after-${id}-${port}`"
                @click.stop="(e: MouseEvent) => emit('add', id, port, undefined, anchorOf(e))"
              />
            </template>
          </div>
        </template>
      </VueFlow>

      <div class="absolute bottom-3 start-3 flex items-center gap-0.5 bg-default border border-default rounded-md p-0.5 shadow-xs">
        <UTooltip :text="t('automations.canvas.zoomOut')">
          <UButton icon="i-lucide-minus" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.zoomOut')" @click="zoomOut()" />
        </UTooltip>
        <UTooltip :text="t('automations.canvas.zoomReset')">
          <UButton size="xs" color="neutral" variant="ghost" class="tabular-nums w-12 justify-center" :aria-label="t('automations.canvas.zoomLevel', { n: zoomPercent })" data-testid="zoom-level" @click="zoomTo(1)">
            {{ zoomPercent }}%
          </UButton>
        </UTooltip>
        <UTooltip :text="t('automations.canvas.zoomIn')">
          <UButton icon="i-lucide-plus" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.zoomIn')" @click="zoomIn()" />
        </UTooltip>
        <USeparator orientation="vertical" class="h-4 mx-0.5" />
        <UTooltip :text="t('automations.canvas.fit')">
          <UButton icon="i-lucide-maximize" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.fit')" data-testid="canvas-fit" @click="fit()" />
        </UTooltip>
        <UTooltip v-if="!readonly" :text="t('automations.canvas.tidy')">
          <UButton icon="i-lucide-layout-grid" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.canvas.tidy')" data-testid="canvas-tidy" @click="arrange" />
        </UTooltip>
      </div>
    </div>
  </UContextMenu>
</template>

<style>
.workflow-canvas {
  background-image: radial-gradient(color-mix(in oklab, var(--ui-border) 55%, transparent) 1px, transparent 1px);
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
.workflow-canvas .workflow-handle {
  width: 22px;
  height: 22px;
  background: transparent;
  border: 0;
  border-radius: 9999px;
}
.workflow-canvas .workflow-handle::after {
  content: '';
  position: absolute;
  inset: 6px;
  background: var(--ui-bg);
  border: 1.5px solid var(--ui-border-accented);
  border-radius: 9999px;
  pointer-events: none;
}
.workflow-canvas .workflow-handle:hover::after,
.workflow-canvas .workflow-handle.connecting::after {
  border-color: var(--ui-primary);
}
.workflow-canvas .workflow-handle-error::after {
  border-color: var(--ui-error);
}
</style>
