<template>
	<div class="space-y-10">
		<AppSectionHeader :title="t('security.title')" :description="t('security.intro')" />

		<section class="space-y-4">
			<h2 class="text-subsection text-highlighted">
				{{ methods?.hasPassword || !methods?.passwordLogin ? t('security.passwordTitle') : t('security.setPasswordTitle') }}
			</h2>
			<p v-if="methods && !methods.passwordLogin" class="text-muted">
				{{ t('security.passwordDisabled') }}
			</p>
			<form v-else class="space-y-4 max-w-md" @submit.prevent="savePassword">
				<p class="text-muted text-pretty">
					{{ methods && !methods.hasPassword ? t('security.setPasswordIntro') : t('password.intro') }}
				</p>
				<input type="text" name="username" autocomplete="username" :value="me?.name" hidden>
				<UFormField v-if="methods?.hasPassword" :label="t('password.current')" name="currentPassword">
					<UInput v-model="currentPassword" type="password" autocomplete="current-password" required class="w-full" />
				</UFormField>
				<UFormField :label="t('password.new')" name="newPassword" :help="t('password.newHelp')">
					<UInput v-model="newPassword" type="password" autocomplete="new-password" required minlength="12" class="w-full" />
				</UFormField>
				<UFormField :label="t('password.confirm')" name="confirm">
					<UInput v-model="confirm" type="password" autocomplete="new-password" required class="w-full" />
				</UFormField>
				<UCheckbox
					v-model="revokeTokens"
					:label="t('password.revokeTokens')"
					:description="t('password.revokeTokensHelp')"
					name="revokeTokens"
				/>
				<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
				<UButton type="submit" :loading="loading">
					{{ methods && !methods.hasPassword ? t('security.setPasswordSubmit') : t('password.submit') }}
				</UButton>
			</form>
		</section>

		<AccountPasskeysSection />

		<AccountTwoFactorSection v-if="methods?.hasPassword" />

		<section v-if="methods?.sso" class="space-y-4">
			<h2 class="text-subsection text-highlighted">
				{{ t('security.ssoTitle') }}
			</h2>
			<div class="flex flex-wrap items-center gap-3 border border-default rounded-md px-3 py-2.5">
				<UIcon name="i-lucide-key-round" class="size-4 shrink-0 text-muted" />
				<p class="min-w-0 flex-1 text-pretty">
					{{ methods.sso.linked ? t('security.ssoLinked', { name: methods.sso.name }) : t('security.ssoNotLinked', { name: methods.sso.name }) }}
				</p>
				<template v-if="methods.sso.linked">
					<UButton color="neutral" variant="ghost" size="sm" @click="link">
						{{ t('security.ssoRelink') }}
					</UButton>
					<UButton
						v-if="methods.passwordLogin"
						color="neutral"
						variant="outline"
						size="sm"
						:loading="unlinking"
						:disabled="!methods.hasPassword"
						@click="unlink"
					>
						{{ t('security.ssoUnlink') }}
					</UButton>
				</template>
				<UButton v-else color="neutral" variant="outline" size="sm" @click="link">
					{{ t('security.ssoLink', { name: methods.sso.name }) }}
				</UButton>
			</div>
			<p v-if="methods.sso.linked && methods.passwordLogin && !methods.hasPassword" class="text-meta text-muted">
				{{ t('security.ssoUnlinkNeedsPassword') }}
			</p>
			<UAlert v-if="ssoError" color="error" variant="subtle" :title="ssoError" icon="i-lucide-circle-alert" />
		</section>

		<AccountSsoServerSection v-if="me?.role === 'admin'" />
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const toast = useToast()
const route = useRoute()
const router = useRouter()
const me = useState<Me | null>('me')
const identity = useIdentityConfirmation()

const { data: methods, refresh } = await useAsyncData('sign-in-methods', () => Api.getSignInMethods().then(r => r.data))

const currentPassword = ref('')
const newPassword = ref('')
const confirm = ref('')
const revokeTokens = ref(false)
const error = ref<string | null>(null)
const loading = ref(false)
const ssoError = ref<string | null>(typeof route.query.sso_error === 'string' ? translateProblem({ code: route.query.sso_error }) : null)
const unlinking = ref(false)

onMounted(() => {
	if (route.query.sso === 'linked') {
		toast.add({ title: t('security.ssoLinkedToast'), color: 'success', icon: 'i-lucide-check' })
	}
	if (route.query.confirmed === 'sso') {
		toast.add({ title: t('confirmIdentity.confirmedToast'), color: 'success', icon: 'i-lucide-check' })
	}
	if (route.query.sso || route.query.sso_error || route.query.confirmed) {
		router.replace({ query: {} })
	}
})

async function savePassword() {
	error.value = null
	if (newPassword.value !== confirm.value) {
		error.value = t('password.mismatch')
		return
	}
	const first = !methods.value?.hasPassword
	loading.value = true
	try {
		const changed = await identity.run(() => Api.changePassword({
			body: { currentPassword: first ? null : currentPassword.value, newPassword: newPassword.value, revokeTokens: revokeTokens.value },
		}))
		if (!changed) return
		currentPassword.value = newPassword.value = confirm.value = ''
		revokeTokens.value = false
		toast.add(first
			? { title: t('security.passwordSet'), color: 'success', icon: 'i-lucide-check' }
			: { title: t('password.changed'), description: t('password.changedDescription'), color: 'success', icon: 'i-lucide-check' })
		await refresh()
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		loading.value = false
	}
}

async function link() {
	ssoError.value = null
	if (await identity.ensure()) await navigateTo('/api/v1/auth/sso/start?intent=link', { external: true })
}

async function unlink() {
	ssoError.value = null
	unlinking.value = true
	try {
		await Api.unlinkSso()
		toast.add({ title: t('security.ssoUnlinkedToast'), color: 'success', icon: 'i-lucide-check' })
		await refresh()
	}
	catch (e) {
		ssoError.value = problemMessage(e)
	}
	finally {
		unlinking.value = false
	}
}
</script>
