<script setup lang="ts">
import type { DropdownMenuItem, TabsItem } from '@nuxt/ui'

const route = useRoute()
const { t } = useI18n()
const toast = useToast()
const catalogue = useWorkflowNodes()
const id = computed(() => String(route.params.id))

const workflow = ref<WorkflowItem | null>(null)
const definition = ref<WorkflowDefinition | null>(null)
const issues = ref<ValidationIssue[]>([])
const shapes = ref(new Map<string, StepShape>())
const loadError = ref<unknown>(null)

function applyValidation(result: { issues: ValidationIssue[], steps: StepShape[] }) {
  issues.value = result.issues
  shapes.value = new Map(result.steps.map(s => [s.stepId, s]))
}

async function load() {
  try {
    const [detail] = await Promise.all([api<WorkflowDetail>(`/api/v1/workflows/${id.value}`), catalogue.load()])
    detail.draft.trigger.settings ??= {}
    workflow.value = detail.workflow
    definition.value = detail.draft
    applyValidation(detail)
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
}

await load()

const tab = ref(route.query.tab === 'runs' ? 'runs' : 'editor')
const tabs = computed<TabsItem[]>(() => [
  { label: t('automations.tabs.editor'), value: 'editor', icon: 'i-lucide-workflow' },
  { label: t('automations.tabs.runs'), value: 'runs', icon: 'i-lucide-history' },
])
watch(tab, value => navigateTo({ query: { ...route.query, tab: value === 'runs' ? 'runs' : undefined } }, { replace: true }))

const graph = computed(() => new WorkflowGraph(definition.value ?? { schemaVersion: 1, kind: 'library', trigger: { type: '' }, steps: [], edges: [] }))
const selected = ref<string | null>(null)
const selectedEdge = ref<number | null>(null)
const suggested = ref(new Map<string, Set<string>>())

function nodeOf(stepId: string) {
  return catalogue.find(graph.value.step(stepId)?.type)
}

function portsOf(stepId: string): string[] {
  const shape = shapes.value.get(stepId)
  const step = graph.value.step(stepId)
  const declared = shape ? shape.ports.filter(p => p !== errorPort) : nodeOf(stepId)?.ports ?? ['next']
  return step?.onError === 'route' ? [...declared, errorPort] : declared
}

function outputsOf(stepId: string): NodeOutput[] {
  return shapes.value.get(stepId)?.outputs ?? nodeOf(stepId)?.outputs ?? []
}

function sourceLabel(source: string) {
  if (source === 'subject') return t('automations.values.subject')
  if (source === triggerId) return t('automations.trigger')
  if (source === 'run') return t('automations.values.run')
  if (source === 'owner') return t('automations.values.owner')
  return catalogue.stepLabel(graph.value.step(source))
}

const selectedStep = computed(() => selected.value ? graph.value.step(selected.value) : undefined)
const selectedChoices = computed(() => selected.value ? valuesFor(graph.value, selected.value, outputsOf) : [])
const selectedIssues = computed(() => issues.value.filter(i => i.stepId === selected.value))
const errors = computed(() => issues.value.filter(i => i.severity === 'error'))
const warnings = computed(() => issues.value.filter(i => i.severity === 'warning'))

const saveState = ref<'saved' | 'saving' | 'failed'>('saved')
let saveTimer: ReturnType<typeof setTimeout> | null = null
let saveSeq = 0
let pending: Promise<void> | null = null

function changed() {
  if (!workflow.value) return
  workflow.value.draftChanged = true
  saveState.value = 'saving'
  if (saveTimer) clearTimeout(saveTimer)
  saveTimer = setTimeout(() => { saveTimer = null; pending = save() }, 500)
}

async function save() {
  if (!definition.value) return
  const seq = ++saveSeq
  try {
    const result = await api<ValidationResponse>(`/api/v1/workflows/${id.value}/draft`, { method: 'PUT', body: { definition: definition.value } })
    if (seq === saveSeq) {
      applyValidation(result)
      saveState.value = 'saved'
    }
  }
  catch (e) {
    if (seq === saveSeq) {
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

const picker = ref<{ kind: 'step' | 'trigger', from: string | null, port: string } | null>(null)
const pickerOpen = computed({
  get: () => !!picker.value,
  set: (v) => { if (!v) picker.value = null },
})

function openPicker(from: string | null, port = 'next') {
  picker.value = { kind: 'step', from, port }
}

function openAdd() {
  const ordered = graph.value.ordered()
  const from = selected.value ?? ordered.at(-1) ?? triggerId
  openPicker(from, portsOf(from)[0] ?? 'next')
}

function suggest(stepId: string, node: NodeItem, settings: Record<string, unknown>) {
  const choices = valuesFor(graph.value, stepId, outputsOf)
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

function pick(node: NodeItem) {
  const d = definition.value
  const context = picker.value
  if (!d || !context) return
  if (context.kind === 'trigger') {
    d.trigger = { type: node.type, settings: {} }
    selected.value = triggerId
    changed()
    return
  }
  const stepId = newStepId(d, node.id)
  const step: StepDefinition = { id: stepId, type: node.type, settings: {} }
  d.steps.push(step)
  if (context.from) d.edges.push(context.port === 'next' ? { from: context.from, to: stepId } : { from: context.from, port: context.port, to: stepId })
  suggest(stepId, node, d.steps.at(-1)!.settings)
  selected.value = stepId
  selectedEdge.value = null
  changed()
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
  d.steps.push({ ...structuredClone(toRaw(step)), id: copyId })
  for (const edge of d.edges.filter(e => e.to === stepId)) d.edges.push({ ...edge, to: copyId })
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
})

function removeSelection() {
  if (tab.value !== 'editor') return
  if (selectedEdge.value !== null) disconnect(selectedEdge.value)
  else if (selected.value && selected.value !== triggerId) removeStep(selected.value)
}

const testOpen = ref(false)
const testing = ref(false)
const testRun = ref<RunDetail | null>(null)
let testTimer: ReturnType<typeof setTimeout> | null = null
const needsTag = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'tessra.core.tag-added')
const testStates = computed(() => testRun.value ? Object.fromEntries(testRun.value.steps.map(s => [s.stepId, s])) : undefined)
const testStep = computed(() => testRun.value && selected.value ? testRun.value.steps.find(s => s.stepId === selected.value) : undefined)
const testHistory = computed(() => testRun.value && selected.value ? testRun.value.history.filter(h => h.stepId === selected.value) : [])

async function startTest(fileId: string, tagId: string | null) {
  testing.value = true
  try {
    await flush()
    const { runId } = await api<{ runId: string }>(`/api/v1/workflows/${id.value}/test`, { method: 'POST', body: { fileId, tagId } })
    testOpen.value = false
    await pollTest(runId)
  }
  catch (e) {
    const data = (e as { data?: Problem }).data
    if (data?.code === 'workflow_invalid' && Array.isArray(data.args?.issues)) issues.value = data.args.issues as ValidationIssue[]
    toast.add({ title: t('automations.test.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    testing.value = false
  }
}

async function pollTest(runId: string) {
  if (testTimer) clearTimeout(testTimer)
  try {
    testRun.value = await api<RunDetail>(`/api/v1/workflow-runs/${runId}`)
  }
  catch (e) {
    toast.add({ title: t('automations.run.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    return
  }
  if (openRunStates.includes(testRun.value.run.state)) testTimer = setTimeout(() => pollTest(runId), 1000)
}

function clearTest() {
  if (testTimer) clearTimeout(testTimer)
  testTimer = null
  testRun.value = null
}

onBeforeUnmount(clearTest)

const publishing = ref(false)
async function publish() {
  publishing.value = true
  try {
    await flush()
    workflow.value = await api<WorkflowItem>(`/api/v1/workflows/${id.value}/publish`, { method: 'POST' })
    toast.add({ title: t('automations.published'), description: workflow.value.enabled ? undefined : t('automations.publishedHelp'), color: 'success', icon: 'i-lucide-check' })
  }
  catch (e) {
    const data = (e as { data?: Problem }).data
    if (data?.code === 'workflow_invalid' && Array.isArray(data.args?.issues)) issues.value = data.args.issues as ValidationIssue[]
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

const renameOpen = ref(false)
const newName = ref('')
async function renameWorkflow() {
  try {
    workflow.value = await api<WorkflowItem>(`/api/v1/workflows/${id.value}`, { method: 'PATCH', body: { name: newName.value.trim() } })
    renameOpen.value = false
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

const menu = computed<DropdownMenuItem[][]>(() => [[
  { label: t('automations.rename'), icon: 'i-lucide-pencil', onSelect: () => { newName.value = workflow.value?.name ?? ''; renameOpen.value = true } },
  { label: t('automations.discard'), icon: 'i-lucide-undo-2', disabled: !workflow.value?.draftChanged || workflow.value?.publishedRevision === null, onSelect: () => { discardOpen.value = true } },
], [
  { label: t('automations.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { deleteOpen.value = true } },
]])

const view = ref<'canvas' | 'outline'>(import.meta.client && window.matchMedia('(min-width: 768px)').matches ? 'canvas' : 'outline')

const isManual = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'tessra.core.manual')

function issueTarget(issue: ValidationIssue) {
  if (issue.stepId) {
    selected.value = issue.stepId
    nextTick(() => {
      const field = issue.path && document.querySelector(`[data-testid="setting-${CSS.escape(issue.path)}"]`)
      ;(field as HTMLElement | null)?.scrollIntoView({ block: 'center' })
    })
  }
}

function issueStep(issue: ValidationIssue) {
  return issue.stepId ? sourceLabel(issue.stepId) : t('automations.issues.workflow')
}
</script>

<template>
  <UDashboardPanel id="workflow" :ui="{ body: tab === 'editor' ? 'p-0 sm:p-0 gap-0 sm:gap-0 flex-row overflow-hidden' : undefined }">
    <template #header>
      <UDashboardNavbar :ui="{ title: 'truncate' }">
        <template #leading>
          <UDashboardSidebarCollapse />
          <UButton to="/automations" icon="i-lucide-arrow-left" color="neutral" variant="ghost" :aria-label="t('automations.back')" />
        </template>
        <template #title>
          <span class="truncate" data-testid="workflow-title">{{ workflow?.name }}</span>
          <template v-if="workflow">
            <UBadge v-if="workflow.publishedRevision === null" color="neutral" variant="subtle" data-testid="draft-status">
              {{ t('automations.status.notPublished') }}
            </UBadge>
            <UBadge v-else-if="workflow.draftChanged" color="neutral" variant="subtle" data-testid="draft-status">
              {{ t('automations.status.unpublishedChanges') }}
            </UBadge>
            <UBadge v-else color="success" variant="subtle" data-testid="draft-status">
              {{ t('automations.status.published', { n: workflow.publishedRevision }) }}
            </UBadge>
          </template>
        </template>
        <template v-if="workflow" #right>
          <span class="text-meta text-muted hidden sm:inline" aria-live="polite" data-testid="save-state">
            {{ t(`automations.save.${saveState}`) }}
          </span>
          <USwitch
            :model-value="workflow.enabled"
            :disabled="workflow.publishedRevision === null || toggling"
            :label="t('automations.enabled')"
            data-testid="workflow-enabled"
            @update:model-value="setEnabled"
          />
          <UButton icon="i-lucide-flask-conical" color="neutral" variant="outline" data-testid="workflow-test" @click="testOpen = true">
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
              <UButton :color="view === 'canvas' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-workflow" :aria-pressed="view === 'canvas'" data-testid="view-canvas" @click="view = 'canvas'">
                <span class="hidden sm:inline">{{ t('automations.view.canvas') }}</span>
              </UButton>
              <UButton :color="view === 'outline' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-list-tree" :aria-pressed="view === 'outline'" data-testid="view-outline" @click="view = 'outline'">
                <span class="hidden sm:inline">{{ t('automations.view.outline') }}</span>
              </UButton>
            </UFieldGroup>
            <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" data-testid="add-step" @click="openAdd">
              {{ t('automations.addStep') }}
            </UButton>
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
        <div class="flex-1 min-w-0 relative" :class="{ 'overflow-y-auto p-4': view === 'outline' }">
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
            v-model:selected="selected"
            v-model:selected-edge="selectedEdge"
            :definition="definition"
            :ports-of="portsOf"
            :issues="issues"
            :states="testStates"
            @connect="connect"
            @add="(from, port) => from ? openPicker(from, port) : openAdd()"
            @remove="removeStep"
            @duplicate="duplicateStep"
            @disconnect="disconnect"
            @change-trigger="picker = { kind: 'trigger', from: null, port: 'next' }"
          />
          <AutomationsWorkflowOutline
            v-else
            v-model:selected="selected"
            :definition="definition"
            :ports-of="portsOf"
            :issues="issues"
            :states="testStates"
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

        <aside class="w-full max-w-sm shrink-0 border-s border-default overflow-y-auto p-4 bg-default max-md:absolute max-md:inset-y-0 max-md:end-0 max-md:z-10 max-md:shadow-lg" :class="{ 'max-md:hidden': !selectedStep }" :aria-label="t('automations.panel')">
          <template v-if="selectedStep">
            <div class="flex justify-end -mt-1 -me-1 mb-1 md:hidden">
              <UButton icon="i-lucide-x" color="neutral" variant="ghost" size="sm" :aria-label="t('common.dismiss')" @click="selected = null" />
            </div>
            <AutomationsStepSettings
              :key="selectedStep.id + selectedStep.type"
              :step="selected === triggerId ? definition.trigger as StepDefinition : selectedStep"
              :node="nodeOf(selectedStep.id)"
              :trigger="selectedStep.id === triggerId"
              :choices="selectedChoices"
              :issues="selectedIssues"
              :suggested="suggested.get(selectedStep.id) ?? new Set()"
              :readonly="false"
              :single-port="(shapes.get(selectedStep.id)?.ports ?? nodeOf(selectedStep.id)?.ports ?? []).filter(p => p !== 'error').join() === 'next'"
              :source-label="sourceLabel"
              @change="changed"
              @unsuggest="unsuggest(selectedStep.id, $event)"
              @rename="rename(selectedStep.id, $event)"
              @change-trigger="picker = { kind: 'trigger', from: null, port: 'next' }"
              @duplicate="duplicateStep(selectedStep.id)"
              @remove="removeStep(selectedStep.id)"
            />
            <div v-if="testStep" class="mt-5 border-t border-default pt-4 space-y-2 text-sm" data-testid="step-test-result">
              <p class="font-medium text-highlighted flex items-center gap-1.5">
                <UIcon :name="stepStatus[testStep.state].icon" class="size-4" :class="statusText[stepStatus[testStep.state].color]" />
                {{ t('automations.test.stepResult', { state: t(`automations.stepStates.${testStep.state}`) }) }}
              </p>
              <template v-for="(entry, i) in testHistory" :key="i">
                <p v-if="entry.errorMessage" class="text-error">
                  {{ entry.errorMessage }}
                </p>
                <p v-if="entry.log" class="whitespace-pre-wrap text-muted">
                  {{ entry.log }}
                </p>
                <div v-if="entry.outputs && Object.keys(entry.outputs).length">
                  <p class="text-meta text-muted mb-1">
                    {{ t('automations.run.outputs') }}
                  </p>
                  <pre class="text-xs font-mono bg-muted rounded-md p-2 overflow-x-auto">{{ JSON.stringify(entry.outputs, null, 2) }}</pre>
                </div>
              </template>
            </div>
          </template>
          <div v-else class="space-y-4" data-testid="issue-summary">
            <p class="text-sm text-muted">
              {{ t('automations.selectHelp') }}
            </p>
            <UAlert v-if="isManual" color="neutral" variant="subtle" icon="i-lucide-info" :description="t('automations.manualHelp')" />
            <div v-if="issues.length" class="space-y-2">
              <p class="font-medium text-highlighted text-sm">
                {{ t('automations.issues.summary', { errors: errors.length, warnings: warnings.length }) }}
              </p>
              <ul class="space-y-1">
                <li v-for="(issue, i) in [...errors, ...warnings]" :key="i">
                  <button
                    type="button"
                    class="w-full flex items-start gap-2 rounded-md px-2 py-1.5 text-start text-sm hover:bg-elevated disabled:cursor-default"
                    :disabled="!issue.stepId"
                    @click="issueTarget(issue)"
                  >
                    <UIcon
                      :name="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
                      class="size-4 shrink-0 mt-0.5"
                      :class="issue.severity === 'error' ? 'text-error' : 'text-warning'"
                    />
                    <span class="min-w-0">
                      <span class="font-medium text-highlighted">{{ issueStep(issue) }}</span>
                      <span class="sr-only">{{ t(`automations.issues.${issue.severity}`) }}</span>
                      <span class="block text-muted">{{ issue.message }}</span>
                    </span>
                  </button>
                </li>
              </ul>
            </div>
            <p v-else class="flex items-center gap-2 text-sm text-muted" data-testid="no-issues">
              <UIcon name="i-lucide-check" class="size-4 text-success" />
              {{ t('automations.issues.none') }}
            </p>
          </div>
        </aside>
      </template>

      <AutomationsWorkflowRuns v-else-if="workflow && tab === 'runs'" :workflow-id="workflow.id" />

      <AutomationsTestDialog v-model:open="testOpen" :needs-tag="needsTag" :busy="testing" @start="startTest" />

      <AutomationsNodePicker
        v-if="definition"
        v-model:open="pickerOpen"
        :kind="picker?.kind ?? 'step'"
        :workflow-kind="definition.kind"
        @pick="pick"
      />

      <UModal v-model:open="renameOpen" :title="t('automations.rename')">
        <template #body>
          <form id="workflow-rename" @submit.prevent="renameWorkflow">
            <UFormField :label="t('automations.name')">
              <UInput v-model="newName" autofocus maxlength="100" class="w-full" />
            </UFormField>
          </form>
        </template>
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="renameOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton type="submit" form="workflow-rename" :disabled="!newName.trim()">
              {{ t('common.save') }}
            </UButton>
          </div>
        </template>
      </UModal>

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
