<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const toast = useToast()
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
  <div class="space-y-4" data-testid="connection-list">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <p class="text-muted max-w-2xl">
        {{ t('connections.intro') }}
        <AppDocsLink path="/automations/connections" class="align-baseline" />
      </p>
      <UButton icon="i-lucide-plus" data-testid="connection-new" @click="openCreate">
        {{ t('connections.new') }}
      </UButton>
    </div>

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

    <div v-else class="border border-default rounded-lg overflow-x-auto">
      <table class="w-full">
        <thead class="text-muted text-meta bg-muted">
          <tr class="border-b border-default">
            <th class="text-start font-medium px-3 py-2">
              {{ t('connections.column.name') }}
            </th>
            <th class="text-start font-medium px-3 py-2 hidden lg:table-cell">
              {{ t('connections.column.category') }}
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
          <tr v-for="item in connections" :key="item.id" class="h-14 hover:bg-elevated/40" data-testid="connection-row">
            <td class="px-3 py-2 max-w-0 w-2/5">
              <div class="flex items-center gap-2.5 min-w-0">
                <ConnectionsServiceLogo :logo="serviceOf(item)?.logo" size="sm" />
                <div class="min-w-0">
                  <NuxtLink v-if="item.installed" :to="`/automations/connections/${item.id}`" class="block font-medium text-highlighted hover:underline truncate" data-testid="connection-link">
                    {{ item.name }}
                  </NuxtLink>
                  <span v-else class="block font-medium text-highlighted truncate">{{ item.name }}</span>
                  <span class="block text-meta text-muted truncate">{{ item.installed ? serviceOf(item)?.name ?? typeName(item.typeId) : t('connections.notInstalled') }}</span>
                </div>
              </div>
            </td>
            <td class="px-3 py-2 text-muted hidden lg:table-cell whitespace-nowrap">
              {{ serviceOf(item) ? categoryName(serviceOf(item)!.category) : '' }}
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
  </div>
</template>
