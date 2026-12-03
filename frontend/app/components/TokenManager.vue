<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const { data: tokens, refresh, error } = await useAsyncData('tokens', () => api<ApiToken[]>('/api/v1/tokens'))
const { data: info } = await useAsyncData('instance', () => api<InstanceInfo>('/api/v1/instance'))

const open = ref(false)
const name = ref('ShareX')
const scopes = ref<string[]>([...shareXScopes])
const expiry = ref<number | 'never'>('never')
const linkExpiry = ref<number | 'never'>('never')
const creating = ref(false)
const createError = ref<string | null>(null)
const created = ref<CreatedToken | null>(null)

const expiryOptions = computed(() => [
  { label: t('tokens.expiry.never'), value: 'never' as const },
  { label: t('tokens.expiry.days30'), value: 30 },
  { label: t('tokens.expiry.days90'), value: 90 },
  { label: t('tokens.expiry.year'), value: 365 },
])

const linkExpiryOptions = computed(() => [
  { label: t('sharex.linkExpiry.never'), value: 'never' as const },
  ...linkExpiryDays.map(d => ({ label: t('sharex.linkExpiry.days', d), value: d })),
])
const canShare = computed(() => scopes.value.includes('shares:create'))

const scopeItems = computed(() => tokenScopes.map(s => ({
  value: s.value,
  label: t(`tokens.scopes.${s.key}.label`),
  description: t(`tokens.scopes.${s.key}.description`),
})))

const revoking = ref<ApiToken | null>(null)
const revokeOpen = computed({
  get: () => !!revoking.value,
  set: (v) => { if (!v) revoking.value = null },
})

function startCreate() {
  name.value = 'ShareX'
  scopes.value = [...shareXScopes]
  expiry.value = 'never'
  linkExpiry.value = 'never'
  createError.value = null
  created.value = null
  open.value = true
}

watch(open, (v) => {
  if (!v) created.value = null
})

async function create() {
  createError.value = null
  creating.value = true
  try {
    created.value = await api<CreatedToken>('/api/v1/tokens', {
      method: 'POST',
      body: {
        name: name.value,
        scopes: scopes.value,
        expiresInDays: expiry.value === 'never' ? null : expiry.value,
        linkExpiresInDays: canShare.value && linkExpiry.value !== 'never' ? linkExpiry.value : null,
      },
    })
    await refresh()
  }
  catch (e) {
    createError.value = problemMessage(e)
  }
  finally {
    creating.value = false
  }
}

async function revoke() {
  const token = revoking.value
  if (!token) return
  try {
    await api(`/api/v1/tokens/${token.id}`, { method: 'DELETE' })
    toast.add({ title: t('tokens.revoked'), description: token.name, color: 'success', icon: 'i-lucide-check' })
    await refresh()
  }
  catch (e) {
    toast.add({ title: t('tokens.revokeError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    revoking.value = null
  }
}

const intakeToken = ref<ApiToken | null>(null)
const intakeOpen = computed({
  get: () => !!intakeToken.value,
  set: (v) => { if (!v) intakeToken.value = null },
})
const intake = reactive<TokenIntake>({ mode: 'automatic', workflowId: null, waitSeconds: 0 })
const intakeSaving = ref(false)
const intakeError = ref<string | null>(null)
const intakeWorkflows = ref<WorkflowItem[]>([])

const intakeModes = computed(() => (['automatic', 'workflow', 'bypass'] as const).map(value => ({
  value,
  label: t(`tokens.intake.${value}`),
  description: t(`tokens.intake.${value}Help`),
})))
const workflowItems = computed(() => intakeWorkflows.value.map(w => ({ label: w.name, value: w.id })))

async function editIntake(token: ApiToken) {
  Object.assign(intake, token.intake)
  intakeError.value = null
  intakeToken.value = token
  try {
    intakeWorkflows.value = (await api<{ items: WorkflowItem[] }>('/api/v1/workflows')).items.filter(w => w.kind === 'intake')
  }
  catch (e) {
    intakeError.value = problemMessage(e)
  }
}

async function saveIntake() {
  const token = intakeToken.value
  if (!token) return
  intakeSaving.value = true
  intakeError.value = null
  try {
    await api(`/api/v1/tokens/${token.id}/intake`, {
      method: 'PUT',
      body: { mode: intake.mode, workflowId: intake.mode === 'workflow' ? intake.workflowId : null, waitSeconds: intake.waitSeconds },
    })
    toast.add({ title: t('tokens.intake.saved'), description: token.name, color: 'success', icon: 'i-lucide-check' })
    intakeToken.value = null
    await refresh()
  }
  catch (e) {
    intakeError.value = problemMessage(e)
  }
  finally {
    intakeSaving.value = false
  }
}

function intakeSummary(token: ApiToken) {
  return token.intake.mode === 'workflow' ? t('tokens.intake.workflow') : t(`tokens.intake.summary.${token.intake.mode}`)
}

function status(token: ApiToken): LinkState {
  if (token.revokedAt) return 'revoked'
  if (token.expiresAt && new Date(token.expiresAt) <= new Date()) return 'expired'
  return 'active'
}
</script>

<template>
  <section class="space-y-4">
    <AppSectionHeader :title="t('tokens.title')" :description="t('tokens.intro')">
      <template #description>
        {{ t('tokens.intro') }}
        <AppDocsLink path="/reference/api" :label="t('docs.api')" class="align-baseline" />
      </template>
      <UButton icon="i-lucide-plus" @click="startCreate">
        {{ t('tokens.new') }}
      </UButton>
    </AppSectionHeader>

    <UAlert v-if="error" color="error" variant="subtle" :title="t('tokens.loadError')" :description="problemMessage(error)" />
    <UEmpty v-else-if="tokens && tokens.length === 0" icon="i-lucide-key-round" :description="t('tokens.empty')" />
    <ul v-else class="divide-y divide-default border border-default rounded-md">
      <li v-for="tk in tokens" :key="tk.id" class="p-3 flex flex-wrap items-center gap-x-4 gap-y-2">
        <div class="min-w-0 flex-1 space-y-1">
          <div class="flex items-center gap-2">
            <span class="font-medium truncate" :class="status(tk) === 'active' ? 'text-highlighted' : 'text-muted'">{{ tk.name }}</span>
            <code class="text-code text-muted">{{ tk.identifier }}…</code>
            <UBadge size="sm" variant="subtle" :color="tokenStatus[status(tk)].color" :icon="tokenStatus[status(tk)].icon">
              {{ t(`common.status.${status(tk)}`) }}
            </UBadge>
          </div>
          <div class="flex flex-wrap gap-1">
            <UBadge v-for="s in tk.scopes" :key="s" size="sm" color="neutral" variant="outline">
              {{ s }}
            </UBadge>
          </div>
          <p class="text-meta text-muted tabular-nums">
            {{ t('tokens.meta', { created: formatDate(tk.createdAt), lastUsed: formatDate(tk.lastUsedAt) }) }}
            <template v-if="tk.expiresAt">
              · {{ t('tokens.expires', { date: formatDate(tk.expiresAt) }) }}
            </template>
            <template v-if="tk.linkExpiresInDays">
              · {{ t('tokens.linkExpiry', tk.linkExpiresInDays) }}
            </template>
            <template v-if="tk.scopes.includes('upload:create')">
              · {{ t('tokens.intake.label') }}: {{ intakeSummary(tk) }}
            </template>
          </p>
        </div>
        <UButton
          v-if="!tk.revokedAt && tk.scopes.includes('upload:create')" size="sm" color="neutral" variant="ghost" icon="i-lucide-inbox"
          :data-testid="`token-intake-${tk.id}`"
          @click="editIntake(tk)"
        >
          {{ t('tokens.intake.button') }}
        </UButton>
        <UButton
          v-if="!tk.revokedAt" size="sm" color="error" variant="ghost" icon="i-lucide-ban"
          @click="revoking = tk"
        >
          {{ t('common.revoke') }}
        </UButton>
      </li>
    </ul>

    <UModal v-model:open="open" :title="created ? t('tokens.createdTitle') : t('tokens.newTitle')" :dismissible="!created">
      <template #body>
        <TokenSecret v-if="created" :created="created" :info="info ?? null" />
        <form v-else id="create-token" class="space-y-4" @submit.prevent="create">
          <UFormField :label="t('tokens.name')" name="name" :help="t('tokens.nameHelp')">
            <UInput v-model="name" required maxlength="100" class="w-full" autofocus />
          </UFormField>
          <UFormField :label="t('tokens.permissions')" name="scopes">
            <UCheckboxGroup v-model="scopes" :items="scopeItems" />
          </UFormField>
          <div class="flex flex-wrap gap-4">
            <UFormField :label="t('tokens.expiresLabel')" name="expiry">
              <USelect v-model="expiry" :items="expiryOptions" class="w-40" />
            </UFormField>
            <UFormField v-if="canShare" :label="t('sharex.linkExpiryLabel')" name="linkExpiry">
              <USelect v-model="linkExpiry" :items="linkExpiryOptions" class="w-40" />
            </UFormField>
          </div>
          <UAlert v-if="createError" color="error" variant="subtle" :title="createError" icon="i-lucide-circle-alert" />
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton v-if="created" @click="open = false">
            {{ t('common.done') }}
          </UButton>
          <template v-else>
            <UButton color="neutral" variant="ghost" @click="open = false">
              {{ t('common.cancel') }}
            </UButton>
            <UButton type="submit" form="create-token" :loading="creating" :disabled="scopes.length === 0">
              {{ t('tokens.create') }}
            </UButton>
          </template>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="intakeOpen" :title="t('tokens.intake.title', { name: intakeToken?.name ?? '' })" :description="t('tokens.intake.description')">
      <template #body>
        <form id="token-intake" class="space-y-4" @submit.prevent="saveIntake">
          <UFormField :label="t('tokens.intake.mode')" name="mode">
            <template #hint>
              <AppDocsLink path="/automations/intake#choosing-a-workflow" />
            </template>
            <URadioGroup v-model="intake.mode" :items="intakeModes" />
          </UFormField>
          <UFormField v-if="intake.mode === 'workflow'" :label="t('tokens.intake.chooseWorkflow')" name="workflowId" :help="workflowItems.length ? undefined : t('tokens.intake.noWorkflows')">
            <USelect :model-value="intake.workflowId ?? undefined" :items="workflowItems" :placeholder="t('tokens.intake.chooseWorkflow')" class="w-full" @update:model-value="intake.workflowId = $event ?? null" />
          </UFormField>
          <UFormField v-if="intake.mode !== 'bypass'" :label="t('tokens.intake.wait')" :help="t('tokens.intake.waitHelp')" name="waitSeconds">
            <UInputNumber v-model="intake.waitSeconds" :min="0" :max="60" class="w-32" />
          </UFormField>
          <UAlert v-if="intakeError" color="error" variant="subtle" :title="intakeError" icon="i-lucide-circle-alert" />
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="intakeToken = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="token-intake" :loading="intakeSaving" :disabled="intake.mode === 'workflow' && !intake.workflowId">
            {{ t('tokens.intake.save') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="revokeOpen" :title="t('tokens.revokeTitle')">
      <template #body>
        <i18n-t keypath="tokens.revokeBody" tag="p" class="text-sm">
          <template #name>
            <strong>{{ revoking?.name }}</strong>
          </template>
        </i18n-t>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="revoking = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" @click="revoke">
            {{ t('common.revoke') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
