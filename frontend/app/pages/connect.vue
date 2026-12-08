<template>
	<main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
		<AppLogo wordmark class="mb-8" />
		<UCard class="w-full max-w-md" data-testid="connect-app">
			<template #header>
				<h1 class="text-section text-highlighted">
					{{ info ? t('connect.title', { name: info.clientName }) : t('connect.fallbackTitle') }}
				</h1>
			</template>
			<UAlert v-if="error" color="error" variant="subtle" icon="i-lucide-circle-alert" :title="t('connect.loadError')" :description="problemMessage(error)" data-testid="connect-error" />
			<form v-else-if="info" class="space-y-5" @submit.prevent="approve">
				<div class="space-y-2">
					<p class="text-muted text-pretty">
						{{ t('connect.intro') }}
					</p>
					<div class="flex flex-wrap items-center gap-2 text-sm">
						<span class="text-muted">{{ t('connect.from') }}</span>
						<code class="text-code text-highlighted" data-testid="connect-host">{{ info.host ?? info.redirectUri }}</code>
						<UBadge v-if="info.verified" size="sm" color="neutral" variant="subtle" icon="i-lucide-globe">
							{{ t('connect.verified') }}
						</UBadge>
					</div>
					<UAlert
						v-if="!info.verified"
						color="warning" variant="subtle" icon="i-lucide-triangle-alert"
						:description="t('connect.unverified', { host: info.host ?? info.redirectUri })"
						data-testid="connect-unverified"
					/>
				</div>
				<UFormField :label="t('connect.permissions')" name="scopes" :help="t('connect.permissionsHelp')">
					<UCheckboxGroup v-model="scopes" :items="scopeItems" data-testid="connect-scopes" />
				</UFormField>
				<UAlert v-if="approveError" color="error" variant="subtle" :title="approveError" icon="i-lucide-circle-alert" />
				<div class="flex justify-end gap-2">
					<UButton color="neutral" variant="ghost" data-testid="connect-deny" @click="deny">
						{{ t('connect.deny') }}
					</UButton>
					<UButton type="submit" :loading="approving" :disabled="scopes.length === 0" data-testid="connect-approve">
						{{ t('connect.approve') }}
					</UButton>
				</div>
				<p class="text-meta text-muted text-pretty">
					{{ t('connect.revokeHint') }}
				</p>
			</form>
		</UCard>
		<AccountConfirmIdentityDialog v-if="confirming" />
	</main>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ layout: false })

const { t } = useI18n()
const identity = useIdentityConfirmation()
const confirming = computed(() => !!identity.pending.value)

// Exactly as the authorization endpoint sent it, so the approval matches the request.
const request = import.meta.client ? window.location.search.slice(1) : ''

const { data: info, error } = await useAsyncData('oauth-consent', () => Api.getOAuthConsent({ query: { request } }).then(r => r.data))

const scopes = ref<string[]>(info.value?.requested.length ? [...info.value.requested] : ['files:read'])
const approving = ref(false)
const approveError = ref<string | null>(null)

const scopeItems = computed(() => (info.value?.available ?? []).map(s => ({
	value: s,
	label: t(`assistants.scopes.${assistantScopeKey(s)}.label`),
	description: t(`assistants.scopes.${assistantScopeKey(s)}.description`),
})))

function authorize(extra: string) {
	window.location.assign(`/oauth/authorize?${request}&${extra}`)
}

function deny() {
	authorize('consent=deny')
}

async function approve() {
	approveError.value = null
	approving.value = true
	try {
		const response = await identity.run(() => Api.approveOAuthConsent({ body: { request, scopes: scopes.value } }))
		if (!response) return
		authorize(`consent_ticket=${encodeURIComponent(response.data.ticket)}`)
	}
	catch (e) {
		approveError.value = problemMessage(e)
	}
	finally {
		approving.value = false
	}
}
</script>
