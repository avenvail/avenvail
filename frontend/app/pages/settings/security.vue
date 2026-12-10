<template>
	<div class="space-y-6">
		<AppSectionHeader :title="t('security.title')" :description="t('security.intro')" docs="/self-hosting/two-factor-and-passkeys" />

		<ul class="divide-y divide-default border border-default rounded-md" data-testid="sign-in-methods">
			<AccountMethodRow
				icon="i-lucide-lock"
				:title="t('security.passwordTitle')"
				:description="methods && !methods.passwordLogin ? t('security.passwordDisabled') : t('security.passwordDescription')"
				:status="passwordStatus"
				testid="password-row"
			>
				<template v-if="methods?.passwordLogin" #actions>
					<UButton color="neutral" variant="outline" size="sm" @click="passwordOpen = true">
						{{ methods.hasPassword ? t('password.submit') : t('security.setPasswordSubmit') }}
					</UButton>
				</template>
			</AccountMethodRow>

			<AccountPasskeysRow />

			<AccountTwoFactorRow v-if="methods?.hasPassword && twoFactor && (twoFactor.available || twoFactor.enabled)" :status="twoFactor" @changed="refreshTwoFactor()" />

			<AccountSsoRow
				v-if="methods?.sso"
				v-model:error="ssoError"
				:sso="methods.sso"
				:password-login="methods.passwordLogin"
				:has-password="methods.hasPassword"
				@changed="refresh"
			/>
		</ul>

		<AccountPasswordDialog v-model:open="passwordOpen" :has-password="!!methods?.hasPassword" :user-name="me?.name" @changed="refreshAll" />
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const toast = useToast()
const route = useRoute()
const router = useRouter()
const me = useState<Me | null>('me')

const [{ data: loadedMethods, refresh }, { data: loadedTwoFactor, refresh: refreshTwoFactor }] = await Promise.all([
	useAsyncData('sign-in-methods', () => Api.getSignInMethods().then(r => r.data)),
	useAsyncData('two-factor', () => Api.getTwoFactorStatus().then(r => r.data)),
])
// A failed refresh resets the data; keep the last good values so open dialogs, such as new recovery codes, stay mounted.
const methods = useLastValue(loadedMethods)
const twoFactor = useLastValue(loadedTwoFactor)

async function refreshAll() {
	await Promise.all([refresh(), refreshTwoFactor()])
}

const passwordOpen = ref(false)
const ssoError = ref<string | null>(typeof route.query.sso_error === 'string' ? translateProblem({ code: route.query.sso_error }) : null)

const passwordStatus = computed(() => {
	if (!methods.value) return undefined
	if (!methods.value.passwordLogin) return t('security.passwordOff')
	return methods.value.hasPassword ? t('security.passwordConfigured') : t('security.passwordNotSet')
})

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
</script>
