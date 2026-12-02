<script setup lang="ts">
const route = useRoute()
const { t } = useI18n()
const toast = useToast()
const catalogue = useWorkflowNodes()
const id = computed(() => String(route.params.id))

const detail = ref<RunDetail | null>(null)
const workflowName = ref('')
const positions = ref<WorkflowLayout['positions']>()
const error = ref<unknown>(null)
const busy = ref(false)
const selected = ref<string | null>(null)

async function load() {
  try {
    const [run] = await Promise.all([api<RunDetail>(`/api/v1/workflow-runs/${id.value}`), catalogue.load()])
    detail.value = run
    error.value = null
    if (!workflowName.value) {
      const workflow = await api<WorkflowDetail>(`/api/v1/workflows/${run.run.workflowId}`).catch(() => null)
      workflowName.value = workflow?.workflow.name ?? ''
      positions.value = workflow?.layout?.positions
    }
  }
  catch (e) {
    error.value = e
  }
}

await load()

const breadcrumb = computed(() => [
  { label: t('nav.workflows'), to: '/automations' },
  ...(detail.value && workflowName.value ? [{ label: workflowName.value, to: `/automations/${detail.value.run.workflowId}?tab=runs` }] : []),
  { label: t('automations.run.title'), ui: { link: 'text-highlighted' } },
])

const open = computed(() => !!detail.value && openRunStates.includes(detail.value.run.state))
let timer: ReturnType<typeof setInterval> | null = null
watch(open, (value) => {
  if (timer) clearInterval(timer)
  timer = value ? setInterval(load, 2000) : null
}, { immediate: true })
onBeforeUnmount(() => { if (timer) clearInterval(timer) })

const graph = computed(() => detail.value ? new WorkflowGraph(detail.value.definition) : null)
const states = computed(() => Object.fromEntries((detail.value?.steps ?? []).map(s => [s.stepId, s])))

function portsOf(stepId: string) {
  const step = graph.value?.step(stepId)
  const node = catalogue.find(step?.type)
  const used = (detail.value?.definition.edges ?? []).filter(e => e.from === stepId).map(e => e.port ?? 'next')
  return [...new Set([...node?.ports ?? ['next'], ...used])]
}

function label(stepId: string) {
  const g = graph.value
  if (!g) return stepId
  const step = g.step(stepId)
  return stepId === triggerId ? t('automations.trigger') : catalogue.stepLabel(step)
}

const entries = computed(() => {
  const history = detail.value?.history ?? []
  const order = graph.value?.ordered() ?? []
  return [...history].sort((a, b) => (order.indexOf(a.stepId) - order.indexOf(b.stepId)) || (a.retryNumber - b.retryNumber))
})

const visible = computed(() => selected.value ? entries.value.filter(e => e.stepId === selected.value) : entries.value)

async function act(action: 'cancel' | 'retry') {
  busy.value = true
  try {
    await api<RunItem>(`/api/v1/workflow-runs/${id.value}/${action}`, { method: 'POST' })
    await load()
  }
  catch (e) {
    toast.add({ title: t(action === 'cancel' ? 'automations.run.cancelError' : 'automations.run.retryError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

const awaiting = computed(() => (detail.value?.steps ?? []).filter(s => s.state === 'needs_confirmation'))

async function confirmStep(stepId: string, action: 'retry' | 'done' | 'fail') {
  busy.value = true
  try {
    await api<RunItem>(`/api/v1/workflow-runs/${id.value}/steps/${encodeURIComponent(stepId)}/confirm`, { method: 'POST', body: { action } })
    await load()
  }
  catch (e) {
    toast.add({ title: t('automations.run.confirm.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

async function resolve(action: 'release' | 'delete') {
  const reservation = detail.value?.reservation
  if (!reservation) return
  busy.value = true
  try {
    await api(`/api/v1/quarantine/${reservation.fileId}${action === 'release' ? '/release' : ''}`, { method: action === 'release' ? 'POST' : 'DELETE' })
    await load()
  }
  catch (e) {
    toast.add({ title: t(action === 'release' ? 'automations.quarantine.releaseError' : 'automations.quarantine.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

const reservationIcon: Record<ReservationState, StatusStyle> = {
  pending: { color: 'info', icon: 'i-lucide-loader' },
  active: { color: 'success', icon: 'i-lucide-check' },
  quarantined: { color: 'warning', icon: 'i-lucide-shield-alert' },
  discarded: { color: 'neutral', icon: 'i-lucide-circle-x' },
  expired: { color: 'neutral', icon: 'i-lucide-circle-x' },
}

function json(value: unknown) {
  return JSON.stringify(value, null, 2)
}

function duration(start: string | null, end: string | null) {
  if (!start || !end) return ''
  const ms = new Date(end).getTime() - new Date(start).getTime()
  return ms < 1000 ? t('automations.run.ms', { n: ms }) : t('automations.run.seconds', { n: (ms / 1000).toFixed(1) })
}
</script>

<template>
  <UDashboardPanel id="workflow-run">
    <template #header>
      <UDashboardNavbar :ui="{ title: 'truncate' }">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #title>
          <UBreadcrumb :items="breadcrumb" class="min-w-0" data-testid="run-breadcrumb" />
          <UBadge v-if="detail?.run.test" color="neutral" variant="subtle" size="sm" class="ms-2 shrink-0" data-testid="run-test-badge">
            {{ t('automations.test.badge') }}
          </UBadge>
          <UBadge v-if="detail?.run.test && (detail.run.testExternalMutations || detail.run.testExternalProcessing)" color="warning" variant="subtle" size="sm" class="ms-1 shrink-0" icon="i-lucide-globe">
            {{ t('automations.test.externalBadge') }}
          </UBadge>
        </template>
        <template v-if="detail" #right>
          <UButton v-if="open" icon="i-lucide-circle-x" color="neutral" variant="outline" :loading="busy" :disabled="detail.run.cancelRequested" data-testid="run-cancel" @click="act('cancel')">
            {{ t('automations.run.cancel') }}
          </UButton>
          <template v-if="detail.reservation?.state === 'quarantined'">
            <UButton icon="i-lucide-download" color="neutral" variant="ghost" :to="`/api/v1/quarantine/${detail.reservation.fileId}/content`" external :aria-label="t('automations.quarantine.download')" />
            <UButton icon="i-lucide-trash-2" color="error" variant="ghost" :loading="busy" data-testid="run-quarantine-delete" @click="resolve('delete')">
              {{ t('automations.quarantine.delete') }}
            </UButton>
            <UButton icon="i-lucide-shield-check" color="neutral" variant="outline" :loading="busy" data-testid="run-quarantine-release" @click="resolve('release')">
              {{ t('automations.quarantine.release') }}
            </UButton>
          </template>
          <UButton v-if="detail.run.retryable" icon="i-lucide-rotate-cw" :loading="busy" data-testid="run-retry" @click="act('retry')">
            {{ t('automations.run.retry') }}
          </UButton>
        </template>
      </UDashboardNavbar>
    </template>

    <template #body>
      <UAlert v-if="error" color="error" variant="subtle" :title="t('automations.run.loadError')" :description="problemMessage(error)" />

      <template v-else-if="detail">
        <dl class="grid grid-cols-[auto_1fr] gap-x-6 gap-y-1.5 text-sm max-w-2xl" data-testid="run-summary">
          <dt class="text-muted">
            {{ t('automations.runs.column.state') }}
          </dt>
          <dd class="flex items-center gap-1.5" data-testid="run-state">
            <UIcon :name="runStatus[detail.run.state].icon" class="size-4" :class="statusText[runStatus[detail.run.state].color]" />
            {{ t(`automations.runStates.${detail.run.state}`) }}
          </dd>
          <template v-if="detail.run.subjectFileId">
            <dt class="text-muted">
              {{ t('automations.runs.column.file') }}
            </dt>
            <dd class="truncate">
              <NuxtLink v-if="detail.run.subjectFileName" :to="{ path: '/', query: { file: detail.run.subjectFileId } }" class="hover:underline">
                {{ detail.run.subjectFileName }}
              </NuxtLink>
              <span v-else class="text-muted">{{ t('automations.runs.fileGone') }}</span>
            </dd>
          </template>
          <dt class="text-muted">
            {{ t('automations.runs.column.started') }}
          </dt>
          <dd class="tabular-nums">
            {{ formatDate(detail.run.startedAt ?? detail.run.createdAt) }}
          </dd>
          <template v-if="detail.run.completedAt">
            <dt class="text-muted">
              {{ t('automations.run.completed') }}
            </dt>
            <dd class="tabular-nums">
              {{ formatDate(detail.run.completedAt) }}
            </dd>
          </template>
          <template v-if="detail.reservation">
            <dt class="text-muted">
              {{ t('automations.reservation.title') }}
            </dt>
            <dd class="flex flex-wrap items-center gap-x-1.5" data-testid="run-reservation">
              <UIcon :name="reservationIcon[detail.reservation.state].icon" class="size-4" :class="statusText[reservationIcon[detail.reservation.state].color]" />
              {{ t(`automations.reservation.${detail.reservation.state}`) }}
              <span v-if="detail.reservation.committedByStepId" class="text-muted">
                · {{ t('automations.reservation.savedBy', { step: label(detail.reservation.committedByStepId) }) }}
              </span>
              <span v-if="detail.reservation.state === 'quarantined' && detail.reservation.expiresAt" class="text-muted">
                · {{ t('automations.reservation.expires', { date: formatDate(detail.reservation.expiresAt) }) }}
              </span>
            </dd>
          </template>
          <template v-if="detail.run.retryNumber">
            <dt class="text-muted">
              {{ t('automations.run.retries') }}
            </dt>
            <dd class="tabular-nums">
              {{ detail.run.retryNumber }}
            </dd>
          </template>
        </dl>

        <UAlert
          v-for="step in awaiting"
          :key="step.stepId"
          color="warning"
          variant="subtle"
          icon="i-lucide-circle-help"
          :title="t('automations.run.confirm.title', { step: label(step.stepId) })"
          :data-testid="`run-confirm-${step.stepId}`"
        >
          <template #description>
            <p>{{ t('automations.run.confirm.description') }}</p>
            <p v-if="step.errorMessage" class="mt-1 text-muted">
              {{ step.errorMessage }}
            </p>
          </template>
          <template #actions>
            <UButton size="sm" icon="i-lucide-rotate-cw" :loading="busy" data-testid="confirm-retry" @click="confirmStep(step.stepId, 'retry')">
              {{ t('automations.run.confirm.retry') }}
            </UButton>
            <UButton size="sm" color="neutral" variant="outline" icon="i-lucide-check" :loading="busy" data-testid="confirm-done" @click="confirmStep(step.stepId, 'done')">
              {{ t('automations.run.confirm.done') }}
            </UButton>
            <UButton size="sm" color="neutral" variant="ghost" icon="i-lucide-x" :loading="busy" data-testid="confirm-fail" @click="confirmStep(step.stepId, 'fail')">
              {{ t('automations.run.confirm.fail') }}
            </UButton>
          </template>
        </UAlert>

        <UAlert v-if="detail.run.errorMessage" color="error" variant="subtle" icon="i-lucide-circle-alert" :title="detail.run.errorCode ?? undefined" :description="detail.run.errorMessage" />

        <div class="h-72 border border-default rounded-lg overflow-hidden max-md:hidden">
          <AutomationsWorkflowCanvas v-model:selected="selected" :definition="detail.definition" :ports-of="portsOf" :positions="positions" :states="states" readonly />
        </div>

        <div class="space-y-2">
          <div class="flex items-center justify-between gap-2">
            <h2 class="font-medium text-highlighted">
              {{ selected ? t('automations.run.stepHistory', { name: label(selected) }) : t('automations.run.history') }}
            </h2>
            <UButton v-if="selected" size="xs" color="neutral" variant="ghost" icon="i-lucide-x" @click="selected = null">
              {{ t('automations.run.allSteps') }}
            </UButton>
          </div>

          <p v-if="detail.run.historyDeleted" class="text-sm text-muted">
            {{ t('automations.run.historyDeleted') }}
          </p>

          <ul class="space-y-2" data-testid="run-steps">
            <li v-for="step in detail.steps.filter(s => !selected || s.stepId === selected)" :key="step.stepId" class="border border-default rounded-md" :data-testid="`run-step-${step.stepId}`">
              <div class="flex flex-wrap items-center gap-2 px-3 py-2">
                <UIcon :name="stepStatus[step.state].icon" class="size-4" :class="statusText[stepStatus[step.state].color]" />
                <span class="font-medium text-highlighted text-sm">{{ label(step.stepId) }}</span>
                <span class="text-meta text-muted">{{ t(`automations.stepStates.${step.state}`) }}</span>
                <UBadge v-if="step.port && step.port !== 'next'" color="neutral" variant="subtle" size="sm">
                  {{ ['true', 'false', 'default', 'error', 'yes', 'no', 'unsure', 'no-text'].includes(step.port) ? t(`automations.ports.${step.port}`) : step.port }}
                </UBadge>
                <span v-if="step.attempts > 1" class="text-meta text-muted">{{ t('automations.run.attempts', step.attempts) }}</span>
                <span class="ms-auto text-meta text-muted tabular-nums">{{ duration(step.startedAt, step.completedAt) }}</span>
              </div>
              <div v-for="(entry, i) in visible.filter(e => e.stepId === step.stepId)" :key="i" class="border-t border-default px-3 py-2 space-y-2 text-sm">
                <p v-if="entry.retryNumber" class="text-meta text-muted">
                  {{ t('automations.run.retryNumber', { n: entry.retryNumber }) }}
                </p>
                <p v-if="entry.errorMessage" class="text-error">
                  {{ entry.errorMessage }}
                </p>
                <p v-if="entry.log" class="whitespace-pre-wrap text-muted">
                  {{ entry.log }}
                </p>
                <UCollapsible v-if="entry.settings || entry.outputs">
                  <UButton size="xs" color="neutral" variant="link" trailing-icon="i-lucide-chevron-down" class="px-0" :label="t('automations.run.details')" />
                  <template #content>
                    <div class="grid md:grid-cols-2 gap-2 pt-2">
                      <div v-if="entry.settings">
                        <p class="text-meta text-muted mb-1">
                          {{ t('automations.run.settings') }}
                        </p>
                        <pre class="text-xs font-mono bg-muted rounded-md p-2 overflow-x-auto">{{ json(entry.settings) }}</pre>
                      </div>
                      <div v-if="entry.outputs">
                        <p class="text-meta text-muted mb-1">
                          {{ t('automations.run.outputs') }}
                        </p>
                        <pre class="text-xs font-mono bg-muted rounded-md p-2 overflow-x-auto">{{ json(entry.outputs) }}</pre>
                      </div>
                    </div>
                  </template>
                </UCollapsible>
              </div>
            </li>
          </ul>
        </div>
      </template>
    </template>
  </UDashboardPanel>
</template>
