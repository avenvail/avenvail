<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('assistants.title')" :description="t('assistants.intro')">
			<template #description>
				{{ t('assistants.intro') }}
				<AppDocsLink path="/library/ai-assistants" class="align-baseline" />
			</template>
			<UButton v-if="status?.enabled" icon="i-lucide-plus" data-testid="assistant-token-new" @click="startCreate">
				{{ t('assistants.tokens.new') }}
			</UButton>
		</AppSectionHeader>

		<UAlert v-if="error" color="error" variant="subtle" :title="t('assistants.loadError')" :description="problemMessage(error)" data-testid="assistants-error" />

		<template v-else-if="status">
			<div v-if="status.canChange" class="rounded-md border border-default p-4 space-y-2" data-testid="assistants-instance">
				<div class="flex items-start justify-between gap-4">
					<div class="space-y-1">
						<p class="font-medium text-highlighted">
							{{ t('assistants.instance.title') }}
						</p>
						<p class="text-sm text-muted">
							{{ t('assistants.instance.description') }}
						</p>
					</div>
					<USwitch
						:model-value="status.enabled"
						:loading="switching"
						:disabled="switching"
						:aria-label="t('assistants.instance.title')"
						data-testid="assistants-enabled"
						@update:model-value="setEnabled"
					/>
				</div>
				<p class="text-meta text-muted">
					{{ t('assistants.instance.privacy') }}
				</p>
			</div>

			<UAlert
				v-if="!status.enabled && !status.canChange"
				color="neutral" variant="subtle" icon="i-lucide-power-off"
				:title="t('assistants.off.title')" :description="t('assistants.off.description')"
				data-testid="assistants-off"
			/>

			<UFormField v-if="status.enabled" :label="t('assistants.endpoint')" :help="t('assistants.endpointHelp')">
				<AppCopyField :value="status.endpointUrl" :label="t('assistants.endpoint')" :copied-title="t('assistants.endpointCopied')" testid="assistants-endpoint" />
			</UFormField>

			<template v-if="tokens">
				<div v-if="status.enabled || apps.length > 0" class="space-y-3" data-testid="assistant-apps-section">
					<div class="space-y-1">
						<h2 class="font-medium text-highlighted">
							{{ t('assistants.apps.title') }}
						</h2>
						<p class="text-sm text-muted text-pretty">
							{{ t('assistants.apps.description') }}
						</p>
					</div>
					<p v-if="apps.length === 0" class="text-sm text-muted" data-testid="assistant-apps-empty">
						{{ t('assistants.apps.empty') }}
					</p>
					<ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="assistant-apps">
						<SettingsAssistantTokenRow v-for="tk in apps" :key="tk.id" :token="tk" @revoke="revoking = $event" />
					</ul>
				</div>
				<div v-if="status.enabled || plainTokens.length > 0" class="space-y-3">
					<h2 class="font-medium text-highlighted">
						{{ t('assistants.tokens.title') }}
					</h2>
					<UEmpty v-if="plainTokens.length === 0" icon="i-lucide-bot" :description="t('assistants.tokens.empty')" />
					<ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="assistant-tokens">
						<SettingsAssistantTokenRow v-for="tk in plainTokens" :key="tk.id" :token="tk" @revoke="revoking = $event" />
					</ul>
				</div>
			</template>
		</template>

		<UModal v-model:open="open" :title="created ? t('assistants.tokens.createdTitle') : t('assistants.tokens.newTitle')" :dismissible="!created">
			<template #body>
				<div v-if="created && status" class="space-y-4" data-testid="assistant-token-created">
					<UAlert color="warning" variant="subtle" icon="i-lucide-triangle-alert" :title="t('tokenSecret.warningTitle')" :description="t('tokenSecret.warningBody')" />
					<UFormField :label="created.name">
						<AppCopyField :value="created.token" :label="created.name" :copy-label="t('tokenSecret.copyToken')" :copied-title="t('tokenSecret.tokenCopied')" testid="assistant-token-secret" />
					</UFormField>
					<UFormField :label="t('assistants.setup.client')" name="client">
						<USelect v-model="client" :items="clientItems" class="w-full sm:w-72" data-testid="assistant-client" />
					</UFormField>
					<div class="space-y-2">
						<p class="text-sm text-muted">
							{{ setup.file ? t(`assistants.setup.${setup.kind}`, { file: setup.file }) : t(`assistants.setup.${setup.kind}`, { url: status.endpointUrl }) }}
						</p>
						<div class="flex gap-2">
							<pre class="flex-1 min-w-0 overflow-x-auto rounded-md bg-elevated px-3 py-2 text-code" data-testid="assistant-setup">{{ setup.text }}</pre>
							<AppIconButton icon="i-lucide-copy" variant="outline" :label="t('assistants.setup.copy')" @click="copySetup" />
						</div>
					</div>
				</div>
				<form v-else id="create-assistant-token" class="space-y-4" @submit.prevent="create">
					<UFormField :label="t('tokens.name')" name="name" :help="t('assistants.tokens.nameHelp')">
						<UInput v-model="name" required maxlength="100" class="w-full" autofocus />
					</UFormField>
					<UFormField :label="t('tokens.permissions')" name="scopes">
						<UCheckboxGroup v-model="scopes" :items="scopeItems" />
					</UFormField>
					<UFormField :label="t('tokens.expiresLabel')" name="expiry">
						<USelect v-model="expiry" :items="expiryOptions" class="w-40" />
					</UFormField>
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
						<UButton type="submit" form="create-assistant-token" :loading="creating" :disabled="scopes.length === 0" data-testid="assistant-token-create">
							{{ t('tokens.create') }}
						</UButton>
					</template>
				</div>
			</template>
		</UModal>

		<AppConfirmDialog
			v-model:open="revokeOpen"
			:title="t(revoking?.clientId ? 'assistants.apps.disconnectTitle' : 'assistants.tokens.revokeTitle')"
			:confirm-label="t(revoking?.clientId ? 'assistants.apps.disconnect' : 'common.revoke')"
			@confirm="revoke"
		>
			<i18n-t :keypath="revoking?.clientId ? 'assistants.apps.disconnectBody' : 'assistants.tokens.revokeBody'" tag="p" class="text-sm">
				<template #name>
					<strong>{{ revoking?.name }}</strong>
				</template>
			</i18n-t>
		</AppConfirmDialog>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const identity = useIdentityConfirmation()

const { data: status, error, refresh: refreshStatus } = await useAsyncData('assistant-status', () => Api.getAssistantStatus().then(r => r.data))
const { data: tokens, refresh: refreshTokens } = await useAsyncData('assistant-tokens', () => Api.listAssistantTokens().then(r => r.data))

const apps = computed(() => (tokens.value ?? []).filter(tk => tk.clientId))
const plainTokens = computed(() => (tokens.value ?? []).filter(tk => !tk.clientId))

const switching = ref(false)

async function setEnabled(enabled: boolean) {
	switching.value = true
	try {
		status.value = (await Api.setAssistantStatus({ body: { enabled } })).data
		toast.add({ title: t(enabled ? 'assistants.instance.turnedOn' : 'assistants.instance.turnedOff'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		notifyError(t('assistants.instance.error'), e)
		await refreshStatus()
	}
	finally {
		switching.value = false
	}
}

const open = ref(false)
const name = ref('')
const scopes = ref<string[]>([])
const expiry = ref<number | 'never'>('never')
const creating = ref(false)
const createError = ref<string | null>(null)
const created = ref<CreatedAssistantToken | null>(null)
const client = ref<AssistantClient>('claudeCode')

const scopeItems = computed(() => (status.value?.scopes ?? []).map(s => ({
	value: s,
	label: t(`assistants.scopes.${assistantScopeKey(s)}.label`),
	description: t(`assistants.scopes.${assistantScopeKey(s)}.description`),
})))

const expiryOptions = computed(() => [
	{ label: t('tokens.expiry.never'), value: 'never' as const },
	{ label: t('tokens.expiry.days30'), value: 30 },
	{ label: t('tokens.expiry.days90'), value: 90 },
	{ label: t('tokens.expiry.year'), value: 365 },
])

const clientItems = computed(() => assistantClients.map(c => ({ value: c, label: t(`assistants.clients.${c}`) })))
const setup = computed(() => assistantSetup(client.value, status.value?.endpointUrl ?? '', created.value?.token ?? ''))

function startCreate() {
	name.value = t('assistants.clients.claudeCode')
	scopes.value = ['files:read']
	expiry.value = 'never'
	createError.value = null
	created.value = null
	client.value = 'claudeCode'
	open.value = true
}

watch(open, (v) => {
	if (!v) created.value = null
})

async function create() {
	createError.value = null
	creating.value = true
	try {
		const response = await identity.run(() => Api.createAssistantToken({
			body: { name: name.value, scopes: scopes.value, expiresInDays: expiry.value === 'never' ? null : expiry.value },
		}))
		if (!response) return
		created.value = response.data
		await refreshTokens()
	}
	catch (e) {
		createError.value = problemMessage(e)
	}
	finally {
		creating.value = false
	}
}

async function copySetup() {
	try {
		await navigator.clipboard.writeText(setup.value.text)
		toast.add({ title: t('assistants.setup.copied'), color: 'success', icon: 'i-lucide-check' })
	}
	catch {
		toast.add({ title: t('fileDetail.copyError'), color: 'warning', icon: 'i-lucide-clipboard-x' })
	}
}

const revoking = ref<AssistantToken | null>(null)
const revokeOpen = computed({
	get: () => !!revoking.value,
	set: (v) => { if (!v) revoking.value = null },
})

async function revoke() {
	const token = revoking.value
	if (!token) return
	try {
		await Api.revokeAssistantToken({ path: { id: token.id } })
		toast.add({ title: t(token.clientId ? 'assistants.apps.disconnected' : 'tokens.revoked'), description: token.name, color: 'success', icon: 'i-lucide-check' })
		await refreshTokens()
	}
	catch (e) {
		notifyError(t('tokens.revokeError'), e)
	}
	finally {
		revoking.value = null
	}
}
</script>
