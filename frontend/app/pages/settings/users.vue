<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

definePageMeta({ admin: true })

const { t } = useI18n()
const toast = useToast()
const copy = useCopyLink()
const me = useState<Me | null>('me')

const users = ref<UserAccount[]>([])
const loadError = ref<unknown>(null)
const loaded = ref(false)

async function load() {
  try {
    users.value = (await api<{ items: UserAccount[] }>('/api/v1/users')).items
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
  finally {
    loaded.value = true
  }
}
await load()

const roleItems = computed(() => [
  { label: t('users.role.member'), description: t('users.roleHelp.member'), value: 'member' },
  { label: t('users.role.admin'), description: t('users.roleHelp.admin'), value: 'admin' },
])

const addOpen = ref(false)
const newName = ref('')
const newRole = ref<'member' | 'admin'>('member')
const addError = ref<string | null>(null)
const busy = ref(false)

function startAdd() {
  newName.value = ''
  newRole.value = 'member'
  addError.value = null
  addOpen.value = true
}

const link = ref<{ userName: string, url: string, expiresAt: string, reset: boolean } | null>(null)
const linkOpen = computed({
  get: () => !!link.value,
  set: (v) => { if (!v) link.value = null },
})

async function add() {
  busy.value = true
  addError.value = null
  try {
    const created = await api<{ user: UserAccount, setupUrl: string, expiresAt: string }>('/api/v1/users', {
      method: 'POST',
      body: { userName: newName.value, role: newRole.value },
    })
    addOpen.value = false
    link.value = { userName: created.user.userName, url: created.setupUrl, expiresAt: created.expiresAt, reset: false }
    await load()
  }
  catch (e) {
    addError.value = problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

type Action = { kind: 'disable' | 'reset' | 'delete', user: UserAccount }
const action = ref<Action | null>(null)
const actionOpen = computed({
  get: () => !!action.value,
  set: (v) => { if (!v) action.value = null },
})
const actionError = ref<string | null>(null)
const confirmName = ref('')

function start(kind: Action['kind'], user: UserAccount) {
  action.value = { kind, user }
  actionError.value = null
  confirmName.value = ''
}

async function update(user: UserAccount, body: { role?: string, disabled?: boolean }, title: string) {
  try {
    await api(`/api/v1/users/${user.id}`, { method: 'PATCH', body })
    toast.add({ title, description: user.userName, color: 'success', icon: 'i-lucide-check' })
    await load()
    return true
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    return false
  }
}

async function submit() {
  const current = action.value
  if (!current) return
  busy.value = true
  actionError.value = null
  try {
    if (current.kind === 'disable') {
      await api(`/api/v1/users/${current.user.id}`, { method: 'PATCH', body: { disabled: true } })
      toast.add({ title: t('users.disabled'), description: current.user.userName, color: 'success', icon: 'i-lucide-check' })
      action.value = null
    }
    else if (current.kind === 'reset') {
      const issued = await api<SetupLink>(`/api/v1/users/${current.user.id}/setup-link`, { method: 'POST' })
      action.value = null
      link.value = { userName: current.user.userName, url: issued.setupUrl, expiresAt: issued.expiresAt, reset: current.user.status !== 'pending' }
    }
    else {
      const result = await api<{ deletedFiles: number }>(`/api/v1/users/${current.user.id}`, { method: 'DELETE' })
      toast.add({
        title: t('users.deleted', { name: current.user.userName }),
        description: t('users.deletedFiles', { n: result.deletedFiles }, result.deletedFiles),
        color: 'success',
        icon: 'i-lucide-check',
      })
      action.value = null
    }
    await load()
  }
  catch (e) {
    actionError.value = problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

function menu(user: UserAccount): DropdownMenuItem[][] {
  return [[
    user.role === 'admin'
      ? { label: t('users.makeMember'), icon: 'i-lucide-user', onSelect: () => update(user, { role: 'member' }, t('users.roleChanged.member')) }
      : { label: t('users.makeAdmin'), icon: 'i-lucide-shield', onSelect: () => update(user, { role: 'admin' }, t('users.roleChanged.admin')) },
    user.status === 'pending'
      ? { label: t('users.newSetupLink'), icon: 'i-lucide-link', onSelect: () => start('reset', user) }
      : { label: t('users.resetPassword'), icon: 'i-lucide-key-round', onSelect: () => start('reset', user) },
  ], [
    user.status === 'disabled'
      ? { label: t('users.enable'), icon: 'i-lucide-circle-check', onSelect: () => update(user, { disabled: false }, t('users.enabled')) }
      : { label: t('users.disable'), icon: 'i-lucide-circle-slash', onSelect: () => start('disable', user) },
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => start('delete', user) },
  ]]
}

function linkExpired(user: UserAccount) {
  return user.setupLinkExpiresAt !== null && new Date(user.setupLinkExpiresAt) <= new Date()
}

const titles = { disable: 'users.disableTitle', reset: 'users.resetTitle', delete: 'users.deleteTitle' } as const
const confirms = { disable: 'users.disable', reset: 'users.resetConfirm', delete: 'users.deleteConfirm' } as const
</script>

<template>
  <section class="space-y-4">
    <AppSectionHeader :title="t('users.title')" :description="t('users.intro')">
      <UButton icon="i-lucide-user-plus" @click="startAdd">
        {{ t('users.add') }}
      </UButton>
    </AppSectionHeader>

    <UAlert v-if="loadError" color="error" variant="subtle" :title="t('users.loadError')" :description="problemMessage(loadError)" />
    <ul v-else-if="loaded" class="divide-y divide-default border border-default rounded-md" data-testid="user-list">
      <li v-for="user in users" :key="user.id" class="flex items-center gap-3 px-3 py-2.5">
        <UIcon :name="user.role === 'admin' ? 'i-lucide-shield' : 'i-lucide-user'" class="size-4 shrink-0 text-muted" />
        <div class="min-w-0 flex-1">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="font-medium text-highlighted truncate">{{ user.userName }}</span>
            <UBadge v-if="user.id === me?.id" color="neutral" variant="subtle" size="sm">
              {{ t('users.you') }}
            </UBadge>
            <UBadge v-if="user.role === 'admin'" color="neutral" variant="outline" size="sm">
              {{ t('users.role.admin') }}
            </UBadge>
            <UBadge v-if="user.twoFactor" color="neutral" variant="outline" size="sm">
              {{ t('users.twoFactor') }}
            </UBadge>
            <UBadge v-if="user.passkeys" color="neutral" variant="outline" size="sm">
              {{ t('users.passkeys', { n: user.passkeys }, user.passkeys) }}
            </UBadge>
            <UBadge v-if="user.sso" color="neutral" variant="outline" size="sm">
              {{ t('users.sso') }}
            </UBadge>
            <UBadge v-if="user.status === 'disabled'" color="warning" variant="subtle" size="sm">
              {{ t('users.status.disabled') }}
            </UBadge>
            <UBadge v-else-if="user.status === 'pending'" :color="linkExpired(user) ? 'warning' : 'info'" variant="subtle" size="sm">
              {{ linkExpired(user) ? t('users.status.linkExpired') : t('users.status.pending') }}
            </UBadge>
          </div>
          <p class="text-meta text-muted tabular-nums">
            {{ t('users.fileCount', { n: user.fileCount }, user.fileCount) }} · {{ formatBytes(user.storageBytes) }}
            ·
            {{ user.status === 'pending' && user.setupLinkExpiresAt
              ? t('users.linkExpires', { date: formatDate(user.setupLinkExpiresAt) })
              : t('users.lastSignIn', { date: formatDate(user.lastSignInAt) }) }}
          </p>
        </div>
        <UDropdownMenu v-if="user.id !== me?.id" :items="menu(user)" :content="{ align: 'end' }">
          <UButton icon="i-lucide-ellipsis-vertical" color="neutral" variant="ghost" size="sm" :aria-label="t('users.actionsFor', { name: user.userName })" />
        </UDropdownMenu>
      </li>
    </ul>

    <UModal v-model:open="addOpen" :title="t('users.addTitle')" :description="t('users.addHelp')">
      <template #body>
        <form id="user-add-form" class="space-y-4" @submit.prevent="add">
          <UFormField :label="t('users.userName')" name="userName" :error="addError ?? undefined">
            <UInput v-model="newName" autofocus autocomplete="off" maxlength="64" class="w-full" />
          </UFormField>
          <UFormField :label="t('users.roleLabel')" name="role">
            <URadioGroup v-model="newRole" :items="roleItems" />
          </UFormField>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="addOpen = false">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="user-add-form" :loading="busy" :disabled="!newName.trim()">
            {{ t('users.create') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="linkOpen" :title="link ? t(link.reset ? 'users.linkTitleReset' : 'users.linkTitle', { name: link.userName }) : ''">
      <template #body>
        <div v-if="link" class="space-y-3">
          <p class="text-muted">
            {{ t('users.linkHelp', { name: link.userName, date: formatDate(link.expiresAt) }) }}
          </p>
          <UFieldGroup class="w-full">
            <UInput :model-value="link.url" readonly class="w-full" :ui="{ base: 'font-mono text-code' }" :aria-label="t('users.setupLink')" data-testid="setup-link" />
            <UButton icon="i-lucide-copy" color="neutral" variant="outline" :aria-label="t('users.copyLink')" @click="copy(link.url)" />
          </UFieldGroup>
          <p class="text-meta text-muted">
            {{ t('users.linkOnce') }}
          </p>
        </div>
      </template>
      <template #footer>
        <div class="flex w-full justify-end">
          <UButton @click="link = null">
            {{ t('common.done') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="actionOpen" :title="action ? t(titles[action.kind], { name: action.user.userName }) : ''">
      <template #body>
        <form v-if="action" id="user-action-form" class="space-y-3" @submit.prevent="submit">
          <p class="text-muted">
            <template v-if="action.kind === 'disable'">
              {{ t('users.disableHelp') }}
            </template>
            <template v-else-if="action.kind === 'reset'">
              {{ action.user.status === 'pending' ? t('users.newLinkHelp') : t('users.resetHelp') }}
            </template>
            <template v-else>
              {{ t('users.deleteFiles', { n: action.user.fileCount, size: formatBytes(action.user.storageBytes) }, action.user.fileCount) }}
              {{ t('users.deleteHelp') }}
            </template>
          </p>
          <UFormField v-if="action.kind === 'delete'" :label="t('users.deleteTypeName', { name: action.user.userName })" name="confirmName">
            <UInput v-model="confirmName" autocomplete="off" class="w-full" />
          </UFormField>
          <UAlert v-if="actionError" color="error" variant="subtle" :title="actionError" icon="i-lucide-circle-alert" />
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="action = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton
            v-if="action"
            type="submit" form="user-action-form" :loading="busy"
            :color="action.kind === 'reset' ? 'primary' : 'error'"
            :disabled="action.kind === 'delete' && confirmName.trim() !== action.user.userName"
          >
            {{ action.kind === 'reset' && action.user.status === 'pending' ? t('users.newSetupLink') : t(confirms[action.kind]) }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
