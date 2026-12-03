<script setup lang="ts">
import type { DropdownMenuItem, TabsItem } from '@nuxt/ui'

const route = useRoute()
const docs = useDocs()
const { t } = useI18n()
const toast = useToast()
const catalogue = useWorkflowNodes()
const id = computed(() => String(route.params.id))

const workflow = ref<WorkflowItem | null>(null)
const definition = ref<WorkflowDefinition | null>(null)
const serverIssues = ref<ValidationIssue[]>([])
const shapes = ref(new Map<string, StepShape>())
const layout = ref<WorkflowLayout>({ positions: {} })
const loadError = ref<unknown>(null)
const canvas = ref<{ fit: () => void, reveal: (id: string) => void, center: (id: string) => void } | null>(null)

function applyValidation(result: { issues: ValidationIssue[], steps: StepShape[] }) {
  serverIssues.value = result.issues
  shapes.value = new Map(result.steps.map(s => [s.stepId, s]))
}

const undoStack = ref<string[]>([])
const redoStack = ref<string[]>([])
const editKey = ref(0)
let snapshot = ''
let lastRecord = 0

function withPositions(d: WorkflowDefinition, saved: WorkflowLayout | null): WorkflowLayout {
  const positions = { ...saved?.positions }
  const auto = layoutGraph(new WorkflowGraph(d))
  for (const [stepId, at] of auto) positions[stepId] ??= at
  return { ...saved, positions }
}

async function load() {
  try {
    const [detail] = await Promise.all([api<WorkflowDetail>(`/api/v1/workflows/${id.value}`), catalogue.load()])
    detail.draft.trigger.settings ??= {}
    workflow.value = detail.workflow
    definition.value = detail.draft
    layout.value = withPositions(detail.draft, detail.layout)
    applyValidation(detail)
    resetHistory()
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
}

await load()

type EditorTab = 'editor' | 'runs' | 'settings'
const tab = computed<EditorTab>({
  get: () => route.query.tab === 'runs' || route.query.tab === 'settings' ? route.query.tab : 'editor',
  set: value => navigateTo({ query: { ...route.query, tab: value === 'editor' ? undefined : value, runs: value === 'runs' ? route.query.runs : undefined } }, { replace: true }),
})
const tabs = computed<TabsItem[]>(() => [
  { label: t('automations.tabs.editor'), value: 'editor', icon: 'i-lucide-workflow' },
  { label: t('automations.tabs.runs'), value: 'runs', icon: 'i-lucide-history' },
  { label: t('automations.tabs.settings'), value: 'settings', icon: 'i-lucide-settings-2' },
])
const runFilter = computed({
  get: () => typeof route.query.runs === 'string' ? route.query.runs : 'all',
  set: (value: string) => navigateTo({ query: { ...route.query, runs: value === 'all' ? undefined : value } }, { replace: true }),
})
const breadcrumb = computed(() => [
  { label: t('nav.workflows'), to: '/automations' },
  { label: workflow.value?.name ?? '', ui: { link: 'text-highlighted' } },
])

const graph = computed(() => new WorkflowGraph(definition.value ?? { schemaVersion: 1, kind: 'library', trigger: { type: '' }, steps: [], edges: [] }))
const selected = ref<string | null>(null)
const selectedEdge = ref<number | null>(null)
const suggested = ref(new Map<string, Set<string>>())

function nodeOf(stepId: string) {
  return catalogue.find(graph.value.step(stepId)?.type)
}

const modelIssues = useAiModelIssues(() => (definition.value?.steps ?? []).map(step => ({ id: step.id, node: catalogue.find(step.type), settings: step.settings })))
const issues = computed(() => [...serverIssues.value, ...modelIssues.value])

function portsOf(stepId: string): string[] {
  const shape = shapes.value.get(stepId)
  const step = graph.value.step(stepId)
  const declared = shape ? shape.ports.filter(p => p !== errorPort) : nodeOf(stepId)?.ports ?? ['next']
  return step?.onError === 'route' ? [...declared, errorPort] : declared
}

function outputsOf(stepId: string): NodeOutput[] {
  return shapes.value.get(stepId)?.outputs ?? nodeOf(stepId)?.outputs ?? []
}

function sourceIcon(source: string) {
  return nodeOf(source)?.icon
}

function sourceLabel(source: string) {
  if (source === 'subject') return t('automations.values.subject')
  if (source === triggerId) return t('automations.trigger')
  if (source === 'run') return t('automations.values.run')
  if (source === 'owner') return t('automations.values.owner')
  return catalogue.stepLabel(graph.value.step(source))
}

const selectedStep = computed(() => selected.value ? graph.value.step(selected.value) : undefined)
const { fields: userFields, refresh: refreshFields } = useFields()
onMounted(() => { refreshFields().catch(() => {}) })
const selectedChoices = computed(() => selected.value ? valuesFor(graph.value, selected.value, outputsOf, userFields.value) : [])
const attempted = ref(false)
const touched = ref(new Set<string>())
const problemsOpen = ref(false)

function touch(stepId: string, path: string) {
  const key = `${stepId}|${path}`
  if (!touched.value.has(key)) touched.value = new Set(touched.value).add(key)
}

function shown(issue: ValidationIssue) {
  if (attempted.value || issue.code !== 'setting_required' || !issue.stepId || !issue.path) return true
  for (const key of touched.value) {
    const [stepId, path] = [key.slice(0, key.indexOf('|')), key.slice(key.indexOf('|') + 1)]
    if (stepId === issue.stepId && (issue.path === path || issue.path.startsWith(`${path}/`))) return true
  }
  return false
}

const selectedIssues = computed(() => issues.value.filter(i => i.stepId === selected.value && shown(i)))
const errors = computed(() => issues.value.filter(i => i.severity === 'error'))

function blocked() {
  if (!errors.value.length) return false
  attempted.value = true
  problemsOpen.value = true
  toast.add({ title: t('automations.problems.blocked'), description: t('automations.problems.blockedHelp'), color: 'error', icon: 'i-lucide-circle-alert' })
  return true
}

async function openTest() {
  await flush()
  if (!blocked()) testOpen.value = true
}

const saveState = ref<'saved' | 'saving' | 'failed'>('saved')
let saveTimer: ReturnType<typeof setTimeout> | null = null
let saveSeq = 0
let pending: Promise<void> | null = null

function changed(coalesce = false) {
  if (!workflow.value) return
  workflow.value.draftChanged = true
  record(coalesce)
  schedule()
}

function moved() {
  record(false)
  schedule()
}

function schedule() {
  saveState.value = 'saving'
  if (saveTimer) clearTimeout(saveTimer)
  saveTimer = setTimeout(() => { saveTimer = null; pending = save() }, 500)
}

async function save() {
  if (!definition.value) return
  const seq = ++saveSeq
  try {
    const result = await api<ValidationResponse>(`/api/v1/workflows/${id.value}/draft`, { method: 'PUT', body: { definition: definition.value, layout: layout.value } })
    if (seq === saveSeq && !saveTimer) {
      applyValidation(result)
      saveState.value = 'saved'
    }
  }
  catch (e) {
    if (seq === saveSeq && !saveTimer) {
      saveState.value = 'failed'
      toast.add({ title: t('automations.saveError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    }
  }
}

async function flush() {
  if (saveTimer) {
    clearTimeout(saveTimer)
    saveTimer = null
    pending = save()
  }
  await pending
}

onBeforeRouteLeave(flush)


function currentSnapshot() {
  return JSON.stringify({ definition: definition.value, layout: layout.value })
}

function resetHistory() {
  undoStack.value = []
  redoStack.value = []
  snapshot = currentSnapshot()
}

function record(coalesce: boolean) {
  const next = currentSnapshot()
  if (next === snapshot) return
  const now = Date.now()
  if (!coalesce || now - lastRecord > 1000 || !undoStack.value.length) {
    undoStack.value = [...undoStack.value.slice(-99), snapshot]
  }
  redoStack.value = []
  lastRecord = coalesce ? now : 0
  snapshot = next
}

function restore(state: string) {
  const parsed = JSON.parse(state) as { definition: WorkflowDefinition, layout: WorkflowLayout }
  definition.value = parsed.definition
  layout.value = parsed.layout
  snapshot = state
  lastRecord = 0
  editKey.value++
  if (selected.value && !graph.value.step(selected.value)) selected.value = null
  selectedEdge.value = null
  if (workflow.value) workflow.value.draftChanged = true
  schedule()
}

function undo() {
  const previous = undoStack.value.at(-1)
  if (previous === undefined || tab.value !== 'editor') return
  undoStack.value = undoStack.value.slice(0, -1)
  redoStack.value = [...redoStack.value, currentSnapshot()]
  restore(previous)
}

function redo() {
  const next = redoStack.value.at(-1)
  if (next === undefined || tab.value !== 'editor') return
  redoStack.value = redoStack.value.slice(0, -1)
  undoStack.value = [...undoStack.value, currentSnapshot()]
  restore(next)
}

type Point = { x: number, y: number }
const nodeGap = { x: 340, y: 96 }

function positionOf(stepId: string): Point {
  return layout.value.positions?.[stepId] ?? layoutGraph(graph.value).get(stepId) ?? { x: 0, y: 0 }
}

function freeSpot(start: Point, except?: string): Point {
  const taken = graph.value.ids.filter(id => id !== except).map(positionOf)
  const spot = { ...start }
  while (taken.some(p => Math.abs(p.x - spot.x) < 240 && Math.abs(p.y - spot.y) < 72)) spot.y += nodeGap.y
  return spot
}

function place(stepId: string, at: Point) {
  const positions = { ...layout.value.positions }
  for (const id of graph.value.ids) positions[id] ??= positionOf(id)
  positions[stepId] = { x: Math.round(at.x), y: Math.round(at.y) }
  layout.value = { ...layout.value, positions }
}

function shiftRight(from: string, except: string) {
  const edges = definition.value?.edges ?? []
  const moving = new Set([from])
  const queue = [from]
  while (queue.length) {
    const id = queue.shift()!
    for (const e of edges) {
      if (e.from === id && e.to !== except && !moving.has(e.to)) {
        moving.add(e.to)
        queue.push(e.to)
      }
    }
  }
  const positions = { ...layout.value.positions }
  for (const id of moving) {
    const at = positionOf(id)
    positions[id] = { x: at.x + nodeGap.x, y: at.y }
  }
  layout.value = { ...layout.value, positions }
}

function moveStep(stepId: string, at: Point) {
  place(stepId, at)
  moved()
}

function arrange() {
  layout.value = { ...layout.value, positions: Object.fromEntries(layoutGraph(graph.value)) }
  moved()
}

const picker = ref<{ kind: 'step' | 'trigger', from: string | null, port: string, insert?: number, at?: Point, anchor?: Point } | null>(null)
const pickerOpen = computed({
  get: () => !!picker.value,
  set: (v) => { if (!v) picker.value = null },
})

function openPicker(from: string | null, port = 'next', at?: Point, anchor?: Point) {
  picker.value = { kind: 'step', from, port, at, anchor }
}

function openInsert(index: number, anchor?: Point) {
  const edge = definition.value?.edges[index]
  if (!edge) return
  picker.value = { kind: 'step', from: edge.from, port: edge.port ?? 'next', insert: index, anchor }
}

function openAdd(at?: Point) {
  const ordered = graph.value.ordered()
  const from = selected.value ?? ordered.at(-1) ?? triggerId
  const ports = portsOf(from).filter(p => p !== errorPort)
  if (ports.length === 1) openPicker(from, ports[0]!, at)
  else picker.value = { kind: 'step', from: null, port: 'next', at: at ?? freeSpot({ x: positionOf(from).x + nodeGap.x, y: positionOf(from).y }) }
}

function suggest(stepId: string, node: NodeItem, settings: Record<string, unknown>) {
  const choices = valuesFor(graph.value, stepId, outputsOf, userFields.value)
  const paths = new Set<string>()
  for (const [key, schema] of Object.entries(node.settings.properties ?? {})) {
    if (!node.settings.required?.includes(key) || settings[key] !== undefined) continue
    if (schema['x-type'] === 'list' && !scalarItem(schema)) settings[key] = [{}]
    if (!schema['x-bindable']) continue
    const path = suggestValue(choices, schema['x-type'])
    if (path) {
      settings[key] = { ref: path }
      paths.add(`/${key}`)
    }
  }
  if (paths.size) suggested.value.set(stepId, paths)
}

/** An inserted content step takes over its successor's content reads, so the successor sees the changed content. */
function rewire(step: StepDefinition, node: NodeItem, nextId: string) {
  const output = outputsOf(step.id).find(o => o.type === 'content')
  const input = Object.entries(node.settings.properties ?? {}).find(([, s]) => s['x-type'] === 'content')?.[0]
  const read = input ? step.settings[input] : undefined
  const next = graph.value.step(nextId)
  const nextNode = next && catalogue.find(next.type)
  if (!output || !isRefBinding(read) || !next || !nextNode) return
  for (const [key, schema] of Object.entries(nextNode.settings.properties ?? {})) {
    const value = next.settings[key]
    if (schema['x-type'] === 'content' && isRefBinding(value) && value.ref === read.ref) next.settings[key] = { ref: `steps.${step.id}.${output.name}` }
  }
}

function pick(node: NodeItem) {
  const d = definition.value
  const context = picker.value
  if (!d || !context) return
  picker.value = null
  if (context.kind === 'trigger') {
    d.trigger = { type: node.type, settings: {} }
    selected.value = triggerId
    changed()
    focusInspector(triggerId)
    return
  }
  const stepId = newStepId(d, node.id)
  const step: StepDefinition = { id: stepId, type: node.type, settings: structuredClone(toRaw(node.initialSettings ?? {})) }
  const replaced = context.insert !== undefined ? d.edges[context.insert] : undefined
  d.steps.push(step)
  if (context.from) d.edges.push(context.port === 'next' ? { from: context.from, to: stepId } : { from: context.from, port: context.port, to: stepId })
  if (replaced) {
    d.edges.splice(context.insert!, 1)
    const out = node.ports.filter(p => p !== errorPort)
    if (out.length === 1 && out[0] === 'next') d.edges.push({ from: stepId, to: replaced.to })
  }
  const source = context.from ? positionOf(context.from) : null
  if (replaced) {
    const target = positionOf(replaced.to)
    shiftRight(replaced.to, stepId)
    place(stepId, target)
  }
  else {
    const index = context.from ? Math.max(0, portsOf(context.from).indexOf(context.port)) : 0
    const others = graph.value.ids.filter(id => id !== stepId)
    place(stepId, context.at ?? freeSpot(source ? { x: source.x + nodeGap.x, y: source.y + index * nodeGap.y } : { x: Math.max(0, ...others.map(id => positionOf(id).x)) + nodeGap.x, y: 0 }, stepId))
  }
  suggest(stepId, node, d.steps.at(-1)!.settings)
  if (replaced) rewire(d.steps.at(-1)!, node, replaced.to)
  nextTick(() => canvas.value?.reveal(stepId))
  selected.value = stepId
  selectedEdge.value = null
  changed()
  focusInspector(stepId)
}

function focusInspector(stepId: string) {
  nextTick(() => requestAnimationFrame(() => {
    if (selected.value !== stepId) return
    const panel = document.querySelector<HTMLElement>('[data-testid="inspector"]')
    const field = panel?.querySelector<HTMLElement>('[data-testid^="setting-"] :is(input, textarea, button[role="combobox"], [role="textbox"], [tabindex="0"], button):not([data-testid="value-mode"])')
    const target = field ?? panel?.querySelector<HTMLElement>('[data-testid="step-configure"]') ?? panel?.querySelector<HTMLElement>('[data-testid="step-more"], [data-testid="change-trigger"]')
    target?.focus({ preventScroll: true })
    target?.scrollIntoView({ block: 'nearest' })
  }))
}

function connect(edge: EdgeDefinition) {
  const d = definition.value
  if (!d) return
  const port = edge.port ?? 'next'
  if (graph.value.wouldCycle(edge.from, edge.to)) {
    toast.add({ title: t('automations.cycle'), color: 'warning', icon: 'i-lucide-triangle-alert' })
    return
  }
  if (d.edges.some(e => e.from === edge.from && (e.port ?? 'next') === port && e.to === edge.to)) return
  d.edges.push(port === 'next' ? { from: edge.from, to: edge.to } : { from: edge.from, port, to: edge.to })
  changed()
}

function disconnect(index: number) {
  definition.value?.edges.splice(index, 1)
  selectedEdge.value = null
  changed()
}

function removeStep(stepId: string) {
  const d = definition.value
  if (!d || stepId === triggerId) return
  d.steps = d.steps.filter(s => s.id !== stepId)
  d.edges = d.edges.filter(e => e.from !== stepId && e.to !== stepId)
  if (layout.value.positions?.[stepId]) {
    const { [stepId]: _, ...positions } = layout.value.positions
    layout.value = { ...layout.value, positions }
  }
  suggested.value.delete(stepId)
  selected.value = null
  changed()
}

function duplicateStep(stepId: string) {
  const d = definition.value
  const step = d?.steps.find(s => s.id === stepId)
  if (!d || !step) return
  const node = catalogue.find(step.type)
  const copyId = newStepId(d, node?.id ?? step.id)
  const at = positionOf(stepId)
  d.steps.push({ ...structuredClone(toRaw(step)), id: copyId })
  for (const edge of d.edges.filter(e => e.to === stepId)) d.edges.push({ ...edge, to: copyId })
  place(copyId, freeSpot({ x: at.x, y: at.y + nodeGap.y }, copyId))
  nextTick(() => canvas.value?.reveal(copyId))
  selected.value = copyId
  changed()
}

function rename(stepId: string, name: string) {
  const step = definition.value?.steps.find(s => s.id === stepId)
  if (!step) return
  if (name.trim()) step.name = name.trim()
  else delete step.name
  changed()
}

function unsuggest(stepId: string, path: string) {
  suggested.value.get(stepId)?.delete(path)
}

defineShortcuts({
  delete: () => removeSelection(),
  backspace: () => removeSelection(),
  meta_z: () => undo(),
  meta_shift_z: () => redo(),
  meta_y: () => redo(),
})

function removeSelection() {
  if (tab.value !== 'editor') return
  if (selectedEdge.value !== null) disconnect(selectedEdge.value)
  else if (selected.value && selected.value !== triggerId) removeStep(selected.value)
}

const testOpen = ref(false)
const configureOpen = ref(false)
const configureFocus = ref<string | null>(null)
let returnToConfigure = false
watch(testOpen, (open) => {
  if (open || !returnToConfigure) return
  returnToConfigure = false
  configureOpen.value = true
})
watch(selected, () => { configureOpen.value = false })

function configure(stepId: string, focus?: string) {
  const node = nodeOf(stepId)
  if (stepId === triggerId || !node || (node.surface ?? 'inline') === 'inline') return false
  selected.value = stepId
  nextTick(() => {
    configureFocus.value = focus ?? null
    configureOpen.value = true
  })
  return true
}

function usages(stepId: string, output: string, value: string) {
  const ref = `steps.${stepId}.${output}`
  const literal = JSON.stringify(value)
  return (definition.value?.steps ?? [])
    .filter(s => s.id !== stepId)
    .filter((s) => {
      const text = JSON.stringify(s.settings ?? {})
      return text.includes(ref) && text.includes(literal)
    })
    .map(s => catalogue.stepLabel(s))
}

const stepBindings = computed(() => {
  const step = selectedStep.value
  if (!step || !definition.value) return null
  return {
    step: selected.value === triggerId ? definition.value.trigger as StepDefinition : step,
    node: nodeOf(step.id),
    trigger: step.id === triggerId,
    choices: selectedChoices.value,
    issues: selectedIssues.value,
    suggested: suggested.value.get(step.id) ?? new Set<string>(),
    readonly: false,
    singlePort: (shapes.value.get(step.id)?.ports ?? nodeOf(step.id)?.ports ?? []).filter(p => p !== 'error').join() === 'next',
    workflowKind: definition.value.kind,
    strict: attempted.value,
    outputs: outputsOf(step.id),
    testStep: testStep.value,
    testHistory: testHistory.value,
    sourceLabel,
    sourceIcon,
    usages: (output: string, value: string) => usages(step.id, output, value),
  }
})

const stepEvents = computed(() => {
  const id = selectedStep.value?.id ?? ''
  return {
    change: () => changed(true),
    unsuggest: (path: string) => unsuggest(id, path),
    touch: (path: string) => touch(id, path),
    rename: (name: string) => rename(id, name),
    changeTrigger: () => { picker.value = { kind: 'trigger', from: null, port: 'next' } },
    duplicate: () => duplicateStep(id),
    remove: () => removeStep(id),
    configure: (focus?: string) => {
      configureFocus.value = focus ?? null
      configureOpen.value = true
    },
    test: () => {
      if (blocked()) return
      returnToConfigure = configureOpen.value
      configureOpen.value = false
      testOpen.value = true
    },
  }
})
const testing = ref(false)
const testRun = ref<RunDetail | null>(null)
const needsTag = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'avenvail.core.tag-added')
const testStates = computed(() => testRun.value ? Object.fromEntries(testRun.value.steps.map(s => [s.stepId, s])) : undefined)
const testStep = computed(() => testRun.value && selected.value ? testRun.value.steps.find(s => s.stepId === selected.value) : undefined)
const testHistory = computed(() => testRun.value && selected.value ? testRun.value.history.filter(h => h.stepId === selected.value) : [])

const testExternal = computed(() => {
  const nodes = (definition.value?.steps ?? []).map(s => catalogue.find(s.type))
  return { processing: nodes.some(n => n?.externalProcessing), mutations: nodes.some(n => n?.externalMutation) }
})

async function startTest(fileId: string, tagId: string | null, switches: { externalProcessing: boolean, externalMutations: boolean }) {
  testing.value = true
  try {
    await flush()
    const { runId } = await api<{ runId: string }>(`/api/v1/workflows/${id.value}/test`, { method: 'POST', body: { fileId, tagId, ...switches } })
    testOpen.value = false
    await pollTest(runId)
  }
  catch (e) {
    const data = (e as { data?: Problem }).data
    if (data?.code === 'workflow_invalid' && Array.isArray(data.args?.issues)) {
      serverIssues.value = data.args.issues as ValidationIssue[]
      attempted.value = true
      problemsOpen.value = true
    }
    toast.add({ title: t('automations.test.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    testing.value = false
  }
}

let testRunId: string | null = null
async function pollTest(runId: string) {
  testRunId = runId
  try {
    const fresh = await api<RunDetail>(`/api/v1/workflow-runs/${runId}`)
    if (testRunId === runId) testRun.value = fresh
  }
  catch (e) {
    toast.add({ title: t('automations.run.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const testOpenRun = computed(() => !!testRun.value && openRunStates.includes(testRun.value.run.state))
useLiveRefresh(async () => { if (testRunId) await pollTest(testRunId) }, {
  events: ['runs.changed'],
  active: () => !!testRunId,
  matches: change => !!testRunId && (change.runIds?.includes(testRunId) ?? false),
  fallback: 2000,
  polling: () => testOpenRun.value,
})

function clearTest() {
  testRunId = null
  testRun.value = null
}

onBeforeUnmount(clearTest)

const publishing = ref(false)
async function publish() {
  publishing.value = true
  try {
    await flush()
    if (blocked()) return
    workflow.value = await api<WorkflowItem>(`/api/v1/workflows/${id.value}/publish`, { method: 'POST' })
    toast.add({ title: t('automations.published'), description: workflow.value.enabled ? undefined : t('automations.publishedHelp'), color: 'success', icon: 'i-lucide-check' })
  }
  catch (e) {
    const data = (e as { data?: Problem }).data
    if (data?.code === 'workflow_invalid' && Array.isArray(data.args?.issues)) {
      serverIssues.value = data.args.issues as ValidationIssue[]
      attempted.value = true
      problemsOpen.value = true
    }
    toast.add({ title: t('automations.publishError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    publishing.value = false
  }
}

const discardOpen = ref(false)
async function discard() {
  try {
    if (saveTimer) clearTimeout(saveTimer)
    saveTimer = null
    await pending
    await api(`/api/v1/workflows/${id.value}/discard`, { method: 'POST' })
    discardOpen.value = false
    selected.value = null
    suggested.value.clear()
    await load()
    saveState.value = 'saved'
  }
  catch (e) {
    toast.add({ title: t('automations.discardError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const toggling = ref(false)
async function setEnabled(enabled: boolean) {
  toggling.value = true
  try {
    workflow.value = await api<WorkflowItem>(`/api/v1/workflows/${id.value}/${enabled ? 'enable' : 'disable'}`, { method: 'POST', body: enabled ? undefined : { cancelRuns: false } })
  }
  catch (e) {
    toast.add({ title: t(enabled ? 'automations.enableError' : 'automations.disableError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    toggling.value = false
  }
}

async function renameWorkflow(name: string) {
  try {
    workflow.value = await api<WorkflowItem>(`/api/v1/workflows/${id.value}`, { method: 'PATCH', body: { name } })
  }
  catch (e) {
    toast.add({ title: t('automations.renameError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const deleteOpen = ref(false)
async function deleteWorkflow() {
  try {
    if (saveTimer) clearTimeout(saveTimer)
    saveTimer = null
    await api(`/api/v1/workflows/${id.value}`, { method: 'DELETE' })
    deleteOpen.value = false
    await navigateTo('/automations')
  }
  catch (e) {
    toast.add({ title: t('automations.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

async function downloadTemplate() {
  try {
    await flush()
    const template = await api<unknown>(`/api/v1/workflows/${id.value}/template`)
    const slug = (workflow.value?.name ?? 'workflow').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'workflow'
    downloadJson(template, `${slug}.avenvail-template.json`)
  }
  catch (e) {
    toast.add({ title: t('automations.templates.downloadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

const menu = computed<DropdownMenuItem[][]>(() => [[
  { label: t('automations.settings.title'), icon: 'i-lucide-settings-2', onSelect: () => { tab.value = 'settings' } },
  { label: t('automations.discard'), icon: 'i-lucide-undo-2', disabled: !workflow.value?.draftChanged || workflow.value?.publishedRevision === null, onSelect: () => { discardOpen.value = true } },
  { label: t('automations.templates.download'), icon: 'i-lucide-file-down', onSelect: downloadTemplate },
], [
  { label: t('automations.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { deleteOpen.value = true } },
]])

const view = ref<'canvas' | 'outline'>(import.meta.client && window.matchMedia('(min-width: 768px)').matches ? 'canvas' : 'outline')
const panelLimits = { min: 320, max: 600 }
const panelWidth = ref(400)
const panelPinned = ref(false)
const panelOpen = ref(false)
const contextKey = computed(() => `avenvail:workflow-context:${id.value}`)

onMounted(() => {
  try {
    const width = Number(localStorage.getItem('avenvail:workflow-panel-width'))
    if (width) panelWidth.value = Math.min(panelLimits.max, Math.max(panelLimits.min, width))
    panelPinned.value = localStorage.getItem('avenvail:workflow-panel-pinned') === 'true'
    const context = JSON.parse(sessionStorage.getItem(contextKey.value) ?? 'null') as { selected?: string | null, view?: 'canvas' | 'outline' } | null
    if (context?.view) view.value = context.view
    if (context?.selected && (context.selected === triggerId || graph.value.step(context.selected))) selected.value = context.selected
  }
  catch {}
  panelOpen.value = panelPinned.value || !!selected.value
})

watch([selected, () => view.value], ([value, mode]) => {
  try {
    sessionStorage.setItem(contextKey.value, JSON.stringify({ selected: value, view: mode }))
  }
  catch {}
})

function setPanelWidth(width: number) {
  panelWidth.value = Math.round(Math.min(panelLimits.max, Math.max(panelLimits.min, width)))
  try {
    localStorage.setItem('avenvail:workflow-panel-width', String(panelWidth.value))
  }
  catch {}
}

function setPanelOpen(open: boolean) {
  panelOpen.value = open
  if (!open && panelPinned.value) setPanelPinned(false)
  if (open && selected.value) revealSelected()
}

function setPanelPinned(pinned: boolean) {
  panelPinned.value = pinned
  if (pinned) panelOpen.value = true
  try {
    localStorage.setItem('avenvail:workflow-panel-pinned', String(pinned))
  }
  catch {}
}

function revealSelected() {
  const stepId = selected.value
  if (stepId) nextTick(() => setTimeout(() => canvas.value?.reveal(stepId), 60))
}

watch(selected, (value) => {
  if (value) {
    const opening = !panelOpen.value
    panelOpen.value = true
    if (opening) revealSelected()
  }
  else if (!panelPinned.value) {
    panelOpen.value = false
  }
})

function startResize(e: PointerEvent) {
  const startX = e.clientX
  const startWidth = panelWidth.value
  const target = e.currentTarget as HTMLElement
  target.setPointerCapture(e.pointerId)
  const move = (m: PointerEvent) => setPanelWidth(startWidth + startX - m.clientX)
  const up = () => {
    target.removeEventListener('pointermove', move)
    target.removeEventListener('pointerup', up)
  }
  target.addEventListener('pointermove', move)
  target.addEventListener('pointerup', up)
}


const isManual = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'avenvail.core.manual')

function goToIssue(issue: ValidationIssue) {
  if (!issue.stepId) {
    if (issue.path?.startsWith('/options')) tab.value = 'settings'
    return
  }
  const stepId = issue.stepId
  selectedEdge.value = null
  selected.value = stepId
  setPanelOpen(true)
  if (issue.path) touch(stepId, issue.path)
  canvas.value?.center(stepId)
  if (issue.path && issue.path !== '/type' && !issue.path.startsWith('/edges') && nodeOf(stepId)?.surface === 'expanded' && configure(stepId, issue.path)) return
  nextTick(() => {
    const field = issue.path && document.querySelector<HTMLElement>(`[data-testid="setting-${CSS.escape(issue.path)}"]`)
    if (!field) return
    field.scrollIntoView({ block: 'center' })
    field.querySelector<HTMLElement>('input, textarea, button[role="combobox"], [tabindex="0"], button')?.focus({ preventScroll: true })
  })
}
</script>

<template>
  <UDashboardPanel id="workflow" :ui="{ body: tab === 'editor' ? 'p-0 sm:p-0 gap-0 sm:gap-0 flex-row overflow-hidden' : undefined }">
    <template #header>
      <UDashboardNavbar :ui="{ title: 'truncate' }">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #title>
          <UBreadcrumb :items="breadcrumb" class="min-w-0" :ui="{ item: 'min-w-0', link: 'min-w-0' }" data-testid="workflow-breadcrumb">
            <template #item-label="{ item, index }">
              <span class="truncate" :data-testid="index === 1 ? 'workflow-title' : undefined">{{ item.label }}</span>
            </template>
          </UBreadcrumb>
          <span v-if="workflow" class="flex items-center gap-1.5 text-meta text-muted font-normal shrink-0">
            <span data-testid="draft-status">{{ workflow.publishedRevision === null ? t('automations.status.notPublished') : workflow.draftChanged ? t('automations.status.unpublishedChanges') : t('automations.status.published', { n: workflow.publishedRevision }) }}</span>
            <template v-if="tab === 'editor'">
              <span aria-hidden="true" class="hidden sm:inline">·</span>
              <span class="hidden sm:inline" :class="{ 'text-error': saveState === 'failed' }" aria-live="polite" data-testid="save-state">{{ t(`automations.save.${saveState}`) }}</span>
            </template>
          </span>
        </template>
        <template v-if="workflow" #right>
          <UTooltip :text="workflow.publishedRevision === null ? t('automations.active.needsPublish') : t('automations.active.help', { n: workflow.publishedRevision })">
            <USwitch
              :model-value="workflow.enabled"
              :disabled="workflow.publishedRevision === null || toggling"
              :label="t('automations.active.label')"
              size="sm"
              class="pe-2 me-1 border-e border-default"
              data-testid="workflow-enabled"
              @update:model-value="setEnabled"
            />
          </UTooltip>
          <UButton icon="i-lucide-flask-conical" color="neutral" variant="outline" data-testid="workflow-test" @click="openTest">
            {{ t('automations.test.action') }}
          </UButton>
          <UButton
            icon="i-lucide-upload"
            :loading="publishing"
            :disabled="!workflow.draftChanged && workflow.publishedRevision !== null"
            data-testid="workflow-publish"
            @click="publish"
          >
            {{ t('automations.publish') }}
          </UButton>
          <UTooltip :text="t('docs.editor')">
            <UButton :to="docs('/automations/editor')" target="_blank" icon="i-lucide-book-open" color="neutral" variant="ghost" :aria-label="t('docs.editor')" data-testid="workflow-docs" />
          </UTooltip>
          <UDropdownMenu :items="menu" :content="{ align: 'end' }">
            <UButton icon="i-lucide-ellipsis" color="neutral" variant="ghost" :aria-label="t('automations.more')" data-testid="workflow-more" />
          </UDropdownMenu>
        </template>
      </UDashboardNavbar>
      <UDashboardToolbar v-if="workflow">
        <template #left>
          <UTabs v-model="tab" :items="tabs" :content="false" variant="link" size="sm" class="-mb-px" />
        </template>
        <template #right>
          <template v-if="tab === 'editor'">
            <UFieldGroup size="sm">
              <UTooltip :text="t('automations.undo')" :kbds="['meta', 'z']">
                <UButton icon="i-lucide-undo-2" color="neutral" variant="outline" :disabled="!undoStack.length" :aria-label="t('automations.undo')" data-testid="undo" @click="undo" />
              </UTooltip>
              <UTooltip :text="t('automations.redo')" :kbds="['meta', 'shift', 'z']">
                <UButton icon="i-lucide-redo-2" color="neutral" variant="outline" :disabled="!redoStack.length" :aria-label="t('automations.redo')" data-testid="redo" @click="redo" />
              </UTooltip>
            </UFieldGroup>
            <UFieldGroup size="sm">
              <UButton :color="view === 'canvas' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-workflow" :aria-pressed="view === 'canvas'" data-testid="view-canvas" @click="view = 'canvas'">
                <span class="hidden sm:inline">{{ t('automations.view.canvas') }}</span>
              </UButton>
              <UButton :color="view === 'outline' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-list-tree" :aria-pressed="view === 'outline'" data-testid="view-outline" @click="view = 'outline'">
                <span class="hidden sm:inline">{{ t('automations.view.outline') }}</span>
              </UButton>
            </UFieldGroup>
            <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" data-testid="add-step" @click="openAdd()">
              {{ t('automations.addStep') }}
            </UButton>
            <UFieldGroup size="sm" class="max-md:hidden">
              <UTooltip :text="panelOpen ? t('automations.inspector.collapse') : t('automations.inspector.expand')">
                <UButton
                  :icon="panelOpen ? 'i-lucide-panel-right-close' : 'i-lucide-panel-right-open'"
                  color="neutral"
                  variant="ghost"
                  :aria-label="panelOpen ? t('automations.inspector.collapse') : t('automations.inspector.expand')"
                  :aria-pressed="panelOpen"
                  data-testid="inspector-toggle"
                  @click="setPanelOpen(!panelOpen)"
                />
              </UTooltip>
              <UTooltip :text="panelPinned ? t('automations.inspector.unpin') : t('automations.inspector.pin')">
                <UButton
                  :icon="panelPinned ? 'i-lucide-pin-off' : 'i-lucide-pin'"
                  :color="panelPinned ? 'primary' : 'neutral'"
                  variant="ghost"
                  :aria-label="panelPinned ? t('automations.inspector.unpin') : t('automations.inspector.pin')"
                  :aria-pressed="panelPinned"
                  data-testid="inspector-pin"
                  @click="setPanelPinned(!panelPinned)"
                />
              </UTooltip>
            </UFieldGroup>
          </template>
        </template>
      </UDashboardToolbar>
    </template>

    <template #body>
      <UAlert v-if="loadError" color="error" variant="subtle" :title="t('automations.loadOneError')" :description="problemMessage(loadError)" class="m-4">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <template v-else-if="workflow && definition && tab === 'editor'">
        <div class="flex-1 min-w-0 flex flex-col">
        <div class="flex-1 min-h-0 relative" :class="{ 'overflow-y-auto p-4': view === 'outline' }">
          <div
            v-if="testRun"
            class="flex flex-wrap items-center gap-2 bg-default border border-default rounded-md px-3 py-1.5 shadow-xs text-sm"
            :class="view === 'canvas' ? 'absolute top-3 start-3 z-10 max-w-[calc(100%-1.5rem)]' : 'mb-3'"
            role="status"
            data-testid="test-status"
          >
            <UIcon :name="runStatus[testRun.run.state].icon" class="size-4 shrink-0" :class="statusText[runStatus[testRun.run.state].color]" />
            <span class="min-w-0 truncate">{{ t('automations.test.status', { state: t(`automations.runStates.${testRun.run.state}`), file: testRun.run.subjectFileName ?? '' }) }}</span>
            <UButton :to="`/automations/runs/${testRun.run.id}`" size="xs" color="neutral" variant="link" class="px-0">
              {{ t('automations.test.details') }}
            </UButton>
            <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.test.clear')" @click="clearTest" />
          </div>
          <AutomationsWorkflowCanvas
            v-if="view === 'canvas'"
            ref="canvas"
            v-model:selected="selected"
            v-model:selected-edge="selectedEdge"
            :definition="definition"
            :ports-of="portsOf"
            :positions="layout.positions"
            :issues="issues"
            :states="testStates"
            :viewport-key="workflow.id"
            :strict="attempted"
            @connect="connect"
            @add="(from, port, at, anchor) => from ? openPicker(from, port, at, anchor) : openAdd(at)"
            @insert="openInsert"
            @move="moveStep"
            @arrange="arrange"
            @remove="removeStep"
            @duplicate="duplicateStep"
            @disconnect="disconnect"
            @change-trigger="picker = { kind: 'trigger', from: null, port: 'next' }"
            @configure="configure"
          />
          <AutomationsWorkflowOutline
            v-else
            v-model:selected="selected"
            :definition="definition"
            :ports-of="portsOf"
            :issues="issues"
            :states="testStates"
            :strict="attempted"
            @connect="connect"
            @disconnect="disconnect"
            @add="openPicker"
          />
          <div v-if="view === 'canvas' && selectedEdge !== null" class="absolute top-3 start-1/2 -translate-x-1/2 flex items-center gap-2 bg-default border border-default rounded-md px-3 py-1.5 shadow-xs text-sm">
            <span class="text-muted">{{ t('automations.edgeSelected') }}</span>
            <UButton icon="i-lucide-unlink" size="xs" color="error" variant="ghost" data-testid="edge-delete" @click="disconnect(selectedEdge)">
              {{ t('automations.removeConnection') }}
            </UButton>
          </div>
        </div>
        <AutomationsProblemsPanel v-model:open="problemsOpen" :issues="issues" :strict="attempted" :source-label="sourceLabel" @select="goToIssue" />
        </div>

        <aside
          v-show="panelOpen"
          class="relative shrink-0 border-s border-default bg-default flex flex-col min-h-0 max-md:absolute max-md:inset-y-0 max-md:end-0 max-md:z-10 max-md:shadow-lg max-md:!w-full max-md:max-w-sm"
          :class="{ 'max-md:hidden': !selectedStep }"
          :style="{ width: `${panelWidth}px` }"
          :aria-label="t('automations.panel')"
          data-testid="inspector"
        >
          <div
            class="absolute inset-y-0 start-0 z-20 w-1.5 -ms-0.5 cursor-ew-resize hover:bg-primary/30 max-md:hidden touch-none"
            role="separator"
            aria-orientation="vertical"
            :aria-label="t('automations.inspector.resize')"
            :aria-valuenow="panelWidth"
            :aria-valuemin="panelLimits.min"
            :aria-valuemax="panelLimits.max"
            tabindex="0"
            @pointerdown="startResize"
            @keydown.left.prevent="setPanelWidth(panelWidth + 16)"
            @keydown.right.prevent="setPanelWidth(panelWidth - 16)"
          />
          <AutomationsStepSettings
            v-if="selectedStep && stepBindings"
            :key="`${selectedStep.id}${selectedStep.type}${editKey}`"
            v-bind="stepBindings"
            v-on="stepEvents"
            @close="selected = null"
          />
          <div v-else class="p-4 space-y-4 overflow-y-auto" data-testid="inspector-empty">
            <p class="text-sm text-muted">
              {{ t('automations.selectHelp') }}
            </p>
            <UAlert v-if="isManual" color="neutral" variant="subtle" icon="i-lucide-info" :description="t('automations.manualHelp')" />
          </div>
        </aside>
      </template>

      <AutomationsWorkflowRuns v-else-if="workflow && tab === 'runs'" v-model:filter="runFilter" :workflow-id="workflow.id" />

      <AutomationsWorkflowSettings
        v-else-if="workflow && definition && tab === 'settings'"
        :workflow="workflow"
        :definition="definition"
        :issues="issues"
        :toggling="toggling"
        @rename="renameWorkflow"
        @set-enabled="setEnabled"
        @change="changed(true)"
      />

      <AutomationsStepEditor
        v-if="selectedStep && stepBindings && !stepBindings.trigger"
        :key="`${selectedStep.id}${selectedStep.type}${editKey}`"
        v-model:open="configureOpen"
        v-bind="stepBindings"
        :focus="configureFocus"
        @change="stepEvents.change"
        @unsuggest="stepEvents.unsuggest"
        @touch="stepEvents.touch"
        @test="stepEvents.test"
      />

      <AutomationsTestDialog v-model:open="testOpen" :needs-tag="needsTag" :busy="testing" :external="testExternal" @start="startTest" />

      <AutomationsNodePicker
        v-if="definition"
        v-model:open="pickerOpen"
        :kind="picker?.kind ?? 'step'"
        :workflow-kind="definition.kind"
        :anchor="picker?.anchor"
        :source-outputs="picker?.from ? outputsOf(picker.from) : []"
        @pick="pick"
      />

      <UModal v-model:open="discardOpen" :title="t('automations.discardTitle')" :description="t('automations.discardHelp')">
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="discardOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" data-testid="discard-confirm" @click="discard">
              {{ t('automations.discard') }}
            </UButton>
          </div>
        </template>
      </UModal>

      <UModal v-model:open="deleteOpen" :title="t('automations.deleteTitle', { name: workflow?.name })" :description="t('automations.deleteHelp')">
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="deleteOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" data-testid="delete-confirm" @click="deleteWorkflow">
              {{ t('common.delete') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>
</template>
