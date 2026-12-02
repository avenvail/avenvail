<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const toast = useToast()
const route = useRoute()
const router = useRouter()
const { connections, refresh, upsert, remove, typeName, canSendTest, serviceOf, categoryName } = useConnections()

const statusStyles: Record<TestStatus, { icon: string, class: string }> = {
  passed: { icon: 'i-lucide-circle-check', class: 'text-success' },
  warning: { icon: 'i-lucide-triangle-alert', class: 'text-warning' },
  failed: { icon: 'i-lucide-circle-x', class: 'text-error' },
  unverified: { icon: 'i-lucide-circle-help', class: 'text-muted' },
}

const loading = ref(false)
const error = ref<unknown>(null)
const busy = ref<string | null>(null)
const dialogOpen = ref(false)
const editing = ref<ConnectionItem | null>(null)
const deleting = ref<ConnectionItem | null>(null)

async function load() {
  loading.value = true
  try {
    await refresh()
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

function openCreate() {
  editing.value = null
  dialogOpen.value = true
}

function openEdit(item: ConnectionItem) {
  editing.value = item
  dialogOpen.value = true
}

async function test(item: ConnectionItem) {
  busy.value = item.id
  try {
    const tested = await api<ConnectionItem>(`/api/v1/connections/${item.id}/test`, { method: 'POST' })
    upsert(tested)
    const status = tested.lastTest?.status ?? 'unverified'
    toast.add({
      title: t(`connections.testResultFor.${status}`, { name: tested.name }),
      color: tested.lastTest?.passed ? 'success' : status === 'failed' ? 'error' : 'warning',
      icon: statusStyles[status].icon,
    })
  }
  catch (e) {
    toast.add({ title: t('connections.testError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

async function sendTest(item: ConnectionItem) {
  busy.value = item.id
  try {
    await api<{ message: string }>(`/api/v1/connections/${item.id}/send-test`, { method: 'POST' })
    toast.add({ title: t('connections.sendTestDone', { name: item.name }), color: 'success', icon: 'i-lucide-send' })
    await refresh().catch(() => {})
  }
  catch (e) {
    toast.add({ title: t('connections.sendTestError', { name: item.name }), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

async function confirmDelete() {
  const item = deleting.value
  if (!item) return
  busy.value = item.id
  try {
    await api(`/api/v1/connections/${item.id}`, { method: 'DELETE' })
    remove(item.id)
    deleting.value = null
  }
  catch (e) {
    toast.add({ title: t('connections.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = null
  }
}

function actions(item: ConnectionItem): DropdownMenuItem[][] {
  return [[
    { label: t('connections.test'), icon: 'i-lucide-plug-zap', disabled: !item.installed, onSelect: () => test(item) },
    ...(canSendTest(item) ? [{ label: t('connections.sendTest'), icon: 'i-lucide-send', disabled: !item.installed, onSelect: () => sendTest(item) }] : []),
    { label: t('connections.edit'), icon: 'i-lucide-pencil', disabled: !item.installed, onSelect: () => openEdit(item) },
    { label: t('connections.details'), icon: 'i-lucide-panel-right', to: `/automations/connections/${item.id}` },
  ], [
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { deleting.value = item } },
  ]]
}

function kindOf(item: ConnectionItem) {
  const category = serviceOf(item)?.category ?? 'other'
  return category.startsWith('ai-') ? 'ai' : category
}

function kindName(kind: string) {
  return kind === 'ai' ? t('connections.kinds.ai') : categoryName(kind)
}

function hosting(item: ConnectionItem) {
  return hostingFor(item.endpoint, item.hosting)
}

const query = computed({
  get: () => typeof route.query.q === 'string' ? route.query.q : '',
  set: (value: string) => router.replace({ query: { ...route.query, q: value || undefined } }),
})
const kind = computed({
  get: () => typeof route.query.type === 'string' ? route.query.type : 'all',
  set: (value: string) => router.replace({ query: { ...route.query, type: value === 'all' ? undefined : value } }),
})
const kindItems = computed(() => [
  { value: 'all', label: t('connections.kinds.all') },
  ...[...new Set(connections.value.map(kindOf))].sort().map(value => ({ value, label: kindName(value) })),
])

const shown = computed(() => {
  const q = query.value.trim().toLowerCase()
  return connections.value.filter((item) => {
    if (kind.value !== 'all' && kindOf(item) !== kind.value) return false
    if (!q) return true
    return [item.name, serviceOf(item)?.name ?? typeName(item.typeId), item.endpoint ?? ''].join(' ').toLowerCase().includes(q)
  })
})

function clearFilters() {
  router.replace({ query: { ...route.query, q: undefined, type: undefined } })
}

function isAi(item: ConnectionItem) {
  return item.provides.some(p => p.id === 'ai.chat')
}

function tokens(item: ConnectionItem) {
  const u = item.today
  if (!u) return 0
  return u.inputTokens + u.outputTokens
}

function compact(n: number) {
  return new Intl.NumberFormat(formatLocale(), { notation: 'compact', maximumFractionDigits: 1 }).format(n)
}
</script>

<template>
  <UDashboardPanel id="connections">
    <template #header>
      <UDashboardNavbar :title="t('nav.connections')">
        <template #leading>
          <UDashboardSidebarCollapse />
        </template>
        <template #right>
          <UButton icon="i-lucide-plus" data-testid="connection-new" @click="openCreate">
            {{ t('connections.new') }}
          </UButton>
        </template>
      </UDashboardNavbar>
      <UDashboardToolbar v-if="connections.length">
        <template #left>
          <UInput
            v-model="query"
            icon="i-lucide-search"
            :placeholder="t('connections.search')"
            :aria-label="t('connections.search')"
            size="sm"
            class="w-full sm:w-64"
            data-testid="connection-search"
          />
          <USelect
            v-model="kind"
            :items="kindItems"
            size="sm"
            class="w-40"
            :aria-label="t('connections.kinds.label')"
            data-testid="connection-type-filter"
          />
        </template>
      </UDashboardToolbar>
    </template>

    <template #body>
      <p class="text-muted text-sm">
        {{ t('connections.description') }}
        <AppDocsLink path="/automations/connections" class="align-baseline" />
      </p>

      <UAlert v-if="error" color="error" variant="subtle" :title="t('connections.loadError')" :description="problemMessage(error)">
        <template #actions>
          <UButton size="xs" color="neutral" variant="outline" @click="load">
            {{ t('common.retry') }}
          </UButton>
        </template>
      </UAlert>

      <UEmpty
        v-else-if="connections.length === 0 && !loading"
        icon="i-lucide-plug"
        :title="t('connections.empty')"
        :description="t('connections.emptyHelp')"
        :actions="[{ label: t('connections.new'), icon: 'i-lucide-plus', onClick: openCreate }]"
        class="py-16"
      />

      <UEmpty
        v-else-if="shown.length === 0"
        icon="i-lucide-search-x"
        :title="t('connections.noMatches')"
        :actions="[{ label: t('connections.clearFilters'), color: 'neutral', variant: 'outline', onClick: clearFilters }]"
        class="py-16"
        data-testid="connection-no-matches"
      />

      <div v-else class="border border-default rounded-lg overflow-x-auto">
        <table class="w-full" data-testid="connection-list">
          <thead class="text-muted text-meta bg-muted">
            <tr class="border-b border-default">
              <th class="text-start font-medium px-3 py-2">
                {{ t('connections.column.name') }}
              </th>
              <th class="text-end font-medium px-3 py-2 hidden md:table-cell">
                {{ t('connections.column.workflows') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden md:table-cell">
                {{ t('connections.column.status') }}
              </th>
              <th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
                {{ t('connections.column.usage') }}
              </th>
              <th class="w-10">
                <span class="sr-only">{{ t('connections.column.actions') }}</span>
              </th>
            </tr>
          </thead>
          <tbody class="divide-y divide-default">
            <tr v-for="item in shown" :key="item.id" class="h-14 hover:bg-elevated/40" data-testid="connection-row">
              <td class="px-3 py-2 max-w-0 w-2/5">
                <div class="flex items-center gap-2.5 min-w-0">
                  <ConnectionsServiceLogo :logo="serviceOf(item)?.logo" size="sm" />
                  <div class="min-w-0">
                    <NuxtLink v-if="item.installed" :to="`/automations/connections/${item.id}`" class="block font-medium text-highlighted hover:underline truncate" data-testid="connection-link">
                      {{ item.name }}
                    </NuxtLink>
                    <span v-else class="block font-medium text-highlighted truncate">{{ item.name }}</span>
                    <span class="block text-meta text-muted truncate" data-testid="connection-type">
                      <template v-if="item.installed">
                        {{ serviceOf(item)?.name ?? typeName(item.typeId) }}<template v-if="hosting(item)"> · {{ t(`connections.hosting.${hosting(item)}`) }}</template>
                      </template>
                      <template v-else>{{ t('connections.notInstalled') }}</template>
                    </span>
                  </div>
                </div>
              </td>
              <td class="px-3 py-2 text-end tabular-nums hidden md:table-cell" :class="item.usedBy.length ? 'text-default' : 'text-muted'" :title="item.usedBy.map(u => u.name).join(', ')">
                {{ item.usedBy.length }}
              </td>
              <td class="px-3 py-2 hidden md:table-cell whitespace-nowrap text-sm" data-testid="connection-status">
                <span v-if="item.lastTest" class="inline-flex items-center gap-1.5" :title="formatDate(item.lastTest.at)">
                  <UIcon :name="statusStyles[item.lastTest.status].icon" class="size-4" :class="statusStyles[item.lastTest.status].class" />
                  <span>{{ t(`connections.lastTest.${item.lastTest.status}`) }}</span>
                  <span class="text-muted">· {{ formatRelative(item.lastTest.at) }}</span>
                </span>
                <span v-else class="text-muted">{{ t('connections.notTested') }}</span>
              </td>
              <td class="px-3 py-2 text-muted hidden lg:table-cell tabular-nums whitespace-nowrap text-sm">
                {{ t('connections.requestsToday', item.today?.requests ?? 0) }}<span v-if="item.limits.perDay"> / {{ compact(item.limits.perDay) }}</span>
                <template v-if="isAi(item)">
                  · {{ t('connections.tokensToday', { n: compact(tokens(item)) }) }}<span v-if="item.limits.tokensPerDay"> / {{ compact(item.limits.tokensPerDay) }}</span>
                </template>
              </td>
              <td class="px-2 py-2 text-end">
                <UDropdownMenu :items="actions(item)" :content="{ align: 'end' }">
                  <UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :loading="busy === item.id" :aria-label="t('connections.more', { name: item.name })" data-testid="connection-more" />
                </UDropdownMenu>
              </td>
            </tr>
          </tbody>
        </table>
      </div>

      <ConnectionsConnectionDialog v-model:open="dialogOpen" :connection="editing" />

      <UModal
        :open="!!deleting"
        :title="t('connections.deleteTitle', { name: deleting?.name ?? '' })"
        :description="deleting?.usedBy.length ? t('connections.deleteInUse', { workflows: deleting.usedBy.map(u => u.name).join(', ') }) : t('connections.deleteHelp')"
        @update:open="v => { if (!v) deleting = null }"
      >
        <template #footer>
          <div class="flex justify-end gap-2 w-full">
            <UButton color="neutral" variant="ghost" @click="deleting = null">
              {{ t('common.cancel') }}
            </UButton>
            <UButton color="error" :loading="!!busy" :disabled="!!deleting?.usedBy.length" data-testid="connection-delete" @click="confirmDelete">
              {{ t('common.delete') }}
            </UButton>
          </div>
        </template>
      </UModal>
    </template>
  </UDashboardPanel>
</template>
