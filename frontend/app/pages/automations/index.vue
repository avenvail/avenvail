<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

const { t, te } = useI18n()
const toast = useToast()
const route = useRoute()
const router = useRouter()
const catalogue = useWorkflowNodes()

if (route.query.tab === 'connections' || route.query.tab === 'quarantine') {
  await navigateTo(`/automations/${route.query.tab}`, { replace: true })
}

const items = ref<WorkflowItem[]>([])
const loading = ref(false)
const error = ref<unknown>(null)
const busy = ref<string | null>(null)

async function load(quiet = false) {
  if (!quiet) loading.value = true
  try {
    const [list] = await Promise.all([
      api<{ items: WorkflowItem[] }>('/api/v1/workflows'),
      catalogue.load(),
    ])
    items.value = list.items
    error.value = null
  }
  catch (e) {
    error.value = e
  }
  finally {
    loading.value = false
  }
}

await load()
useLiveRefresh(() => load(true), { events: ['workflows.changed'], fallback: 60_000 })

type StatusFilter = 'all' | 'active' | 'inactive' | 'draft' | 'changes' | 'failing'
const statuses: StatusFilter[] = ['all', 'active', 'inactive', 'draft', 'changes', 'failing']

const query = computed({
  get: () => typeof route.query.q === 'string' ? route.query.q : '',
  set: (value: string) => router.replace({ query: { ...route.query, q: value || undefined } }),
})
const status = computed<StatusFilter>({
  get: () => statuses.includes(route.query.status as StatusFilter) ? route.query.status as StatusFilter : 'all',
  set: value => router.replace({ query: { ...route.query, status: value === 'all' ? undefined : value } }),
})
const statusItems = computed(() => statuses.map(value => ({ value, label: t(`automations.filter.${value}`) })))

function matchesStatus(item: WorkflowItem, filter: StatusFilter) {
  switch (filter) {
    case 'active': return item.enabled
    case 'inactive': return item.publishedRevision !== null && !item.enabled
    case 'draft': return item.publishedRevision === null
    case 'changes': return item.publishedRevision !== null && item.draftChanged
    case 'failing': return item.recentFailures > 0
    default: return true
  }
}

const shown = computed(() => {
  const q = query.value.trim().toLowerCase()
  return items.value.filter(item => matchesStatus(item, status.value) && (!q || item.name.toLowerCase().includes(q) || triggerName(item).toLowerCase().includes(q)))
})

function clearFilters() {
  router.replace({ query: { ...route.query, q: undefined, status: undefined } })
}

const triggers = computed(() => catalogue.nodes.value.filter(n => n.kind === 'trigger' && n.latest && n.workflowKind === 'library'))
const triggerItems = computed(() => triggers.value.map(n => ({ label: catalogue.nodeName(n), value: n.type, icon: n.icon || undefined })))

const createOpen = ref(false)
const createName = ref('')
const createTrigger = ref('avenvail.core.manual@1')
const createKind = ref<'library' | 'intake'>('library')
const createStart = ref<'empty' | 'template'>('empty')
const kindItems = computed(() => (['library', 'intake'] as const).map(value => ({
  value,
  label: t(`automations.kind.${value}`),
  description: t(`automations.kind.${value}Help`),
})))
const startItems = computed(() => [
  { value: 'empty', label: t('automations.templates.empty'), icon: 'i-lucide-file-plus' },
  { value: 'template', label: t('automations.templates.fromTemplate'), icon: 'i-lucide-layout-template' },
])
const creating = ref(false)

const templates = ref<TemplateItem[]>([])
const imported = ref<{ item: TemplateItem, document: unknown } | null>(null)
const templateId = ref<string | undefined>()
const templateChoices = ref<Record<string, string | undefined>>({})

function templateName(item: TemplateItem) {
  const key = `workflowTemplates.${item.id}.name`
  return item.id && te(key, 'en') ? t(key) : item.name
}

function templateDescription(item: TemplateItem) {
  const key = `workflowTemplates.${item.id}.description`
  return item.id && te(key, 'en') ? t(key) : item.description ?? ''
}

const IMPORTED = '__imported__'
const templateItems = computed(() => [
  ...(imported.value ? [{ value: IMPORTED, label: imported.value.item.name, description: imported.value.item.description ?? t('automations.templates.importedHelp'), disabled: !imported.value.item.available }] : []),
  ...templates.value.map(item => ({
    value: item.id!,
    label: templateName(item),
    description: item.available ? templateDescription(item) : t('automations.templates.unavailable'),
    disabled: !item.available,
  })),
])
const template = computed(() => templateId.value === IMPORTED ? imported.value?.item : templates.value.find(i => i.id === templateId.value))

watch(template, (item) => {
  if (item) createName.value = templateId.value === IMPORTED ? item.name : templateName(item)
})

async function loadTemplates() {
  if (templates.value.length) return
  try {
    templates.value = (await api<{ items: TemplateItem[] }>('/api/v1/workflow-templates')).items
  }
  catch (e) {
    toast.add({ title: t('automations.templates.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

function openCreate(start: 'empty' | 'template' = 'empty') {
  createName.value = ''
  createKind.value = 'library'
  createTrigger.value = triggers.value.find(n => n.id === 'avenvail.core.manual')?.type ?? triggers.value[0]?.type ?? ''
  createStart.value = start
  imported.value = null
  templateId.value = undefined
  createOpen.value = true
  loadTemplates()
}

watch(createStart, (start) => {
  if (start === 'template' && !templateId.value) templateId.value = templates.value.find(i => i.available)?.id ?? undefined
})

const fileInput = ref<HTMLInputElement | null>(null)

async function importFile(event: Event) {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  input.value = ''
  if (!file) return
  try {
    let document: unknown
    try {
      document = JSON.parse(await file.text())
    }
    catch {
      throw new Error(t('automations.templates.notJson'))
    }
    const item = await api<TemplateItem>('/api/v1/workflow-templates/inspect', { method: 'POST', body: { template: document } })
    openCreate('template')
    imported.value = { item, document }
    templateId.value = IMPORTED
  }
  catch (e) {
    toast.add({ title: t('automations.templates.importError'), description: e instanceof Error && !(e as { data?: unknown }).data ? e.message : problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
}

async function create() {
  const name = createName.value.trim()
  if (!name) return
  creating.value = true
  try {
    let created: WorkflowItem
    if (createStart.value === 'template') {
      if (!template.value) return
      const source = templateId.value === IMPORTED ? { template: imported.value!.document } : { templateId: templateId.value }
      created = await api<WorkflowItem>('/api/v1/workflows/import', { method: 'POST', body: { name, ...source, resources: templateResources(templateChoices.value) } })
    }
    else {
      const body = createKind.value === 'intake'
        ? { name, kind: 'intake' }
        : { name, kind: 'library', definition: { schemaVersion: 1, kind: 'library', trigger: { type: createTrigger.value }, steps: [], edges: [] } satisfies WorkflowDefinition }
      created = await api<WorkflowItem>('/api/v1/workflows', { method: 'POST', body })
    }
    createOpen.value = false
    await navigateTo(`/automations/${created.id}`)
  }
  catch (e) {
    toast.add({ title: t('automations.createError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    creating.value = false
  }
}

async function setEnabled(item: WorkflowItem, enabled: boolean) {
  busy.value = item.id
  try {
    const updated = await api<WorkflowItem>(`/api/v1/workflows/${item.id}/${enabled ? 'enable' : 'disable'}`, { method: 'POST', body: enabled ? undefined : { cancelRuns: false } })
    Object.assign(item, updated)
  }
  catch (e) {
    toast.add({ title: t(enabled ? 'automations.enableError' : 'automations.disableError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

const intakeTrigger = 'avenvail.core.file-received@1'

function triggerType(item: WorkflowItem) {
  return item.triggerType ?? (item.kind === 'intake' ? intakeTrigger : null)
}

function triggerName(item: WorkflowItem) {
  const type = triggerType(item)
  return type ? catalogue.nodeName(catalogue.find(type), type) : ''
}

function triggerIcon(item: WorkflowItem) {
  return catalogue.find(triggerType(item) ?? undefined)?.icon || 'i-lucide-zap'
}

const deleting = ref<WorkflowItem | null>(null)
const deleteBusy = ref(false)

async function confirmDelete() {
  const item = deleting.value
  if (!item) return
  deleteBusy.value = true
  try {
    await api(`/api/v1/workflows/${item.id}`, { method: 'DELETE' })
    items.value = items.value.filter(i => i.id !== item.id)
    deleting.value = null
  }
  catch (e) {
    toast.add({ title: t('automations.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    deleteBusy.value = false
  }
}

function actions(item: WorkflowItem): DropdownMenuItem[][] {
  return [[
    { label: t('automations.actions.edit'), icon: 'i-lucide-pencil', to: `/automations/${item.id}` },
    { label: t('automations.actions.runs'), icon: 'i-lucide-history', to: `/automations/${item.id}?tab=runs` },
    { label: t('automations.settings.title'), icon: 'i-lucide-settings-2', to: `/automations/${item.id}?tab=settings` },
  ], [
    item.enabled
      ? { label: t('automations.actions.disable'), icon: 'i-lucide-pause', disabled: busy.value === item.id, onSelect: () => setEnabled(item, false) }
      : { label: t('automations.actions.enable'), icon: 'i-lucide-play', disabled: item.publishedRevision === null || busy.value === item.id, onSelect: () => setEnabled(item, true) },
  ], [
    { label: t('automations.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { deleting.value = item } },
  ]]
}
</script>

<template>
  <UDashboardPanel id="automations">
    <template #header>
      <UDashboardNavbar :title="t('nav.workflows')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #right>
          <input ref="fileInput" type="file" accept=".json,application/json" class="hidden" data-testid="template-file" @change="importFile">
          <UButton icon="i-lucide-file-up" color="neutral" variant="outline" data-testid="workflow-import" @click="fileInput?.click()">
            <span class="hidden sm:inline">{{ t('automations.templates.import') }}</span>
          </UButton>
          <UButton icon="i-lucide-plus" data-testid="workflow-new" @click="openCreate()">
            {{ t('automations.new') }}
          </UButton>
        </template>
      </UDashboardNavbar>
      <UDashboardToolbar v-if="items.length">
        <template #left>
          <UInput
            v-model="query"
            icon="i-lucide-search"
            :placeholder="t('automations.search')"
            :aria-label="t('automations.search')"
            size="sm"
            class="w-full sm:w-64"
            data-testid="workflow-search"
          />
          <USelect
            v-model="status"
            :items="statusItems"
            size="sm"
            class="w-44"
            :aria-label="t('automations.filter.label')"
            data-testid="workflow-status-filter"
          />
        </template>
      </UDashboardToolbar>
    </template>

    <template #body>
      <p class="text-muted text-sm">
        {{ t('automations.description') }}
        <AppDocsLink path="/automations" :label="t('docs.automations')" class="align-baseline" />
      </p>

      <UAlert v-if="error" color="error" variant="subtle" :title="t('automations.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load()">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <UEmpty
        v-else-if="items.length === 0 && !loading"
        icon="i-lucide-workflow"
        :title="t('automations.empty')"
        :description="t('automations.emptyHelp')"
        :actions="[{ label: t('automations.new'), icon: 'i-lucide-plus', onClick: () => openCreate() }, { label: t('automations.templates.fromTemplate'), icon: 'i-lucide-layout-template', color: 'neutral', variant: 'outline', onClick: () => openCreate('template') }]"
        class="py-16"
      />

      <UEmpty
        v-else-if="shown.length === 0"
        icon="i-lucide-search-x"
        :title="t('automations.noMatches')"
        :actions="[{ label: t('automations.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]"
        class="py-16"
        data-testid="workflow-no-matches"
      />

      <div v-else class="border border-default rounded-lg overflow-x-auto">
        <table class="w-full" data-testid="workflow-list">
          <thead class="text-muted text-meta bg-muted">
            <tr class="border-b border-default">
              <th class="text-start font-medium px-3 py-2">
                {{ t('automations.column.name') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('automations.column.trigger') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('automations.column.lastRun') }}
              </th>
              <th class="text-end font-medium px-3 py-2">
                {{ t('automations.column.enabled') }}
              </th>
              <th class="w-10">
                <span class="sr-only">{{ t('automations.column.actions') }}</span>
              </th>
            </tr>
          </thead>
          <tbody class="divide-y divide-default">
            <tr v-for="item in shown" :key="item.id" class="h-14 hover:bg-elevated/40" data-testid="workflow-row">
              <td class="px-3 py-2 max-w-0 w-1/2">
                <NuxtLink :to="`/automations/${item.id}`" class="font-medium text-highlighted hover:underline truncate block" :title="item.name">
                  {{ item.name }}
                </NuxtLink>
                <div class="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-meta text-muted">
                  <span class="md:hidden">{{ triggerName(item) }}</span>
                  <span v-if="item.publishedRevision === null" data-testid="workflow-status">{{ t('automations.status.notPublished') }}</span>
                  <span v-else-if="item.draftChanged" data-testid="workflow-status">{{ t('automations.status.unpublishedChanges') }}</span>
                  <NuxtLink
                    v-if="item.recentFailures"
                    :to="`/automations/${item.id}?tab=runs&runs=failed`"
                    class="text-error inline-flex items-center gap-1 min-h-6 hover:underline"
                    data-testid="workflow-failures"
                  >
                    <UIcon name="i-lucide-circle-alert" class="size-3.5" />
                    {{ t('automations.recentFailures', item.recentFailures) }}
                  </NuxtLink>
                </div>
              </td>
              <td class="px-3 py-2 text-muted hidden md:table-cell" data-testid="workflow-trigger">
                <span v-if="triggerType(item)" class="inline-flex items-center gap-1.5 min-w-0">
                  <UIcon :name="triggerIcon(item)" class="size-4 shrink-0" />
                  <span class="truncate">{{ triggerName(item) }}</span>
                </span>
                <span v-else class="text-dimmed">—</span>
              </td>
              <td class="px-3 py-2 text-muted whitespace-nowrap hidden md:table-cell">
                <NuxtLink v-if="item.lastRun" :to="`/automations/runs/${item.lastRun.id}`" class="inline-flex items-center gap-1.5 hover:underline">
                  <UIcon :name="runStatus[item.lastRun.state].icon" class="size-4" :class="statusText[runStatus[item.lastRun.state].color]" />
                  <span class="tabular-nums">{{ formatDate(item.lastRun.createdAt) }}</span>
                </NuxtLink>
                <span v-else>{{ t('common.never') }}</span>
              </td>
              <td class="px-3 py-2 text-end">
                <USwitch
                  :model-value="item.enabled"
                  :disabled="item.publishedRevision === null || busy === item.id"
                  :aria-label="t('automations.enableFor', { name: item.name })"
                  class="inline-flex"
                  @update:model-value="setEnabled(item, $event)"
                />
              </td>
              <td class="px-2 py-2 text-end">
                <UDropdownMenu :items="actions(item)" :content="{ align: 'end' }">
                  <UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.moreFor', { name: item.name })" data-testid="workflow-more" />
                </UDropdownMenu>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <UModal
        :open="!!deleting"
        :title="t('automations.deleteTitle', { name: deleting?.name ?? '' })"
        :description="t('automations.deleteHelp')"
        @update:open="v => { if (!v) deleting = null }"
      >
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="deleting = null">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" :loading="deleteBusy" data-testid="delete-confirm" @click="confirmDelete">
              {{ t('common.delete') }}
            </UButton>
          </div>
        </template>
      </UModal>

      <UModal v-model:open="createOpen" :title="t('automations.new')" :description="createStart === 'template' ? t('automations.templates.help') : t('automations.newHelp')" :ui="{ content: 'sm:max-w-xl' }">
        <template #body>
          <UTabs v-model="createStart" :items="startItems" :content="false" class="mb-4" data-testid="workflow-start" />
          <form id="workflow-create" class="space-y-4" @submit.prevent="create">
            <template v-if="createStart === 'template'">
              <URadioGroup v-model="templateId" :items="templateItems" variant="card" :aria-label="t('automations.templates.fromTemplate')" data-testid="template-list" />
              <template v-if="template">
                <UFormField :label="t('automations.name')" required>
                  <UInput v-model="createName" maxlength="100" class="w-full" data-testid="workflow-name" />
                </UFormField>
                <Suspense>
                  <AutomationsTemplateSetup v-if="template.resources.length" :key="templateId" v-model:choices="templateChoices" :template="template" />
                </Suspense>
                <p class="text-meta text-muted">
                  {{ t('automations.templates.draftNote') }}
                  <AppDocsLink path="/automations/templates" class="align-baseline" />
                </p>
              </template>
            </template>
            <template v-else>
              <UFormField :label="t('automations.name')" required>
                <UInput v-model="createName" autofocus maxlength="100" class="w-full" data-testid="workflow-name" />
              </UFormField>
              <UFormField :label="t('automations.kind.label')">
                <template #hint>
                  <AppDocsLink path="/automations#two-kinds-of-workflow" />
                </template>
                <URadioGroup v-model="createKind" :items="kindItems" data-testid="workflow-kind" />
              </UFormField>
              <UFormField v-if="createKind === 'library'" :label="t('automations.trigger')" :help="catalogue.nodeDescription(catalogue.find(createTrigger))">
                <USelect v-model="createTrigger" :items="triggerItems" class="w-full" data-testid="workflow-trigger" />
              </UFormField>
            </template>
          </form>
        </template>
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="createOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton type="submit" form="workflow-create" :loading="creating" :disabled="!createName.trim() || (createStart === 'template' && !template?.available)" data-testid="workflow-create">
              {{ createStart === 'template' ? t('automations.templates.add') : t('automations.create') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>
</template>
