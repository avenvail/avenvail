<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const route = useRoute()
const router = useRouter()
const catalogue = useWorkflowNodes()

const items = ref<WorkflowItem[]>([])
const loading = ref(false)
const error = ref<unknown>(null)
const busy = ref<string | null>(null)
const quarantineCount = ref<number | null>(null)

async function load() {
  loading.value = true
  try {
    const [list, quarantined] = await Promise.all([
      api<{ items: WorkflowItem[] }>('/api/v1/workflows'),
      api<QuarantineItem[]>('/api/v1/quarantine').catch(() => null),
      catalogue.load(),
    ])
    items.value = list.items
    if (quarantined) quarantineCount.value = quarantined.length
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

const tab = computed({
  get: () => route.query.tab === 'quarantine' || route.query.tab === 'connections' ? route.query.tab as string : 'workflows',
  set: (value: string) => router.replace({ query: { ...route.query, tab: value === 'workflows' ? undefined : value } }),
})
const tabs = computed(() => [
  { label: t('automations.quarantine.workflowsTab'), value: 'workflows', icon: 'i-lucide-workflow' },
  { label: t('connections.tab'), value: 'connections', icon: 'i-lucide-plug' },
  { label: t('automations.quarantine.tab'), value: 'quarantine', icon: 'i-lucide-shield-alert', badge: quarantineCount.value ? { label: String(quarantineCount.value), color: 'warning' as const, variant: 'subtle' as const } : undefined },
])

const triggers = computed(() => catalogue.nodes.value.filter(n => n.kind === 'trigger' && n.latest && n.workflowKind === 'library'))
const triggerItems = computed(() => triggers.value.map(n => ({ label: catalogue.nodeName(n), value: n.type, icon: n.icon || undefined })))

const createOpen = ref(false)
const createName = ref('')
const createTrigger = ref('tessra.core.manual@1')
const createKind = ref<'library' | 'intake'>('library')
const kindItems = computed(() => (['library', 'intake'] as const).map(value => ({
  value,
  label: t(`automations.kind.${value}`),
  description: t(`automations.kind.${value}Help`),
})))
const creating = ref(false)

function openCreate() {
  createName.value = ''
  createKind.value = 'library'
  createTrigger.value = triggers.value.find(n => n.id === 'tessra.core.manual')?.type ?? triggers.value[0]?.type ?? ''
  createOpen.value = true
}

async function create() {
  const name = createName.value.trim()
  if (!name) return
  creating.value = true
  try {
    const body = createKind.value === 'intake'
      ? { name, kind: 'intake' }
      : { name, kind: 'library', definition: { schemaVersion: 1, kind: 'library', trigger: { type: createTrigger.value }, steps: [], edges: [] } satisfies WorkflowDefinition }
    const created = await api<WorkflowItem>('/api/v1/workflows', { method: 'POST', body })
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

function triggerName(item: WorkflowItem) {
  return catalogue.nodeName(catalogue.find(item.triggerType ?? undefined), item.triggerType ?? '')
}
</script>

<template>
  <UDashboardPanel id="automations">
    <template #header>
      <UDashboardNavbar :title="t('nav.automations')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template v-if="tab === 'workflows'" #right>
          <UButton icon="i-lucide-plus" data-testid="workflow-new" @click="openCreate">
            {{ t('automations.new') }}
          </UButton>
        </template>
      </UDashboardNavbar>
    </template>

    <template #body>
      <p v-if="tab === 'workflows'" class="text-muted max-w-2xl">
        {{ t('automations.intro') }}
        <AppDocsLink path="/automations" :label="t('docs.automations')" class="align-baseline" />
      </p>

      <UTabs v-model="tab" :items="tabs" :content="false" variant="link" class="w-full" data-testid="automations-tabs" />

      <AutomationsQuarantineList v-if="tab === 'quarantine'" @count="quarantineCount = $event" />

      <ConnectionsConnectionList v-else-if="tab === 'connections'" />

      <UAlert v-else-if="error" color="error" variant="subtle" :title="t('automations.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <UEmpty
        v-else-if="items.length === 0 && !loading"
        icon="i-lucide-workflow"
        :title="t('automations.empty')"
        :description="t('automations.emptyHelp')"
        :actions="[{ label: t('automations.new'), icon: 'i-lucide-plus', onClick: openCreate }]"
        class="py-16"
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
            </tr>
          </thead>
          <tbody class="divide-y divide-default">
            <tr v-for="item in items" :key="item.id" class="h-14" data-testid="workflow-row">
              <td class="px-3 py-2 max-w-0 w-1/2">
                <NuxtLink :to="`/automations/${item.id}`" class="font-medium text-highlighted hover:underline truncate block" :title="item.name">
                  {{ item.name }}
                </NuxtLink>
                <div class="flex flex-wrap items-center gap-1.5 mt-0.5">
                  <UBadge v-if="item.kind === 'intake'" color="neutral" variant="outline" size="sm" icon="i-lucide-inbox" data-testid="workflow-intake-badge">
                    {{ t('automations.kind.intakeBadge') }}
                  </UBadge>
                  <UBadge v-if="item.publishedRevision === null" color="neutral" variant="subtle" size="sm">
                    {{ t('automations.status.notPublished') }}
                  </UBadge>
                  <UBadge v-else-if="item.draftChanged" color="neutral" variant="subtle" size="sm">
                    {{ t('automations.status.unpublishedChanges') }}
                  </UBadge>
                  <span v-if="item.recentFailures" class="text-meta text-error flex items-center gap-1">
                    <UIcon name="i-lucide-circle-alert" class="size-3.5" />
                    {{ t('automations.recentFailures', item.recentFailures) }}
                  </span>
                </div>
              </td>
              <td class="px-3 py-2 text-muted hidden md:table-cell">
                {{ triggerName(item) }}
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
            </tr>
          </tbody>
        </table>
      </div>

      <UModal v-model:open="createOpen" :title="t('automations.new')" :description="t('automations.newHelp')">
        <template #body>
          <form id="workflow-create" class="space-y-4" @submit.prevent="create">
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
          </form>
        </template>
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="createOpen = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton type="submit" form="workflow-create" :loading="creating" :disabled="!createName.trim()" data-testid="workflow-create">
              {{ t('automations.create') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>
</template>
