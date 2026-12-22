<template>
	<main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
		<AppLogo wordmark class="mb-8" />
		<UCard class="w-full max-w-sm">
			<template #header>
				<h1 class="text-section text-highlighted">
					{{ userName ? t('join.title', { name: userName }) : t('join.titleGeneric') }}
				</h1>
			</template>
			<div v-if="checking" class="flex justify-center py-6">
				<UIcon name="i-lucide-loader-circle" class="size-5 animate-spin text-muted" :aria-label="t('join.checking')" />
			</div>
			<div v-else-if="invalid" class="space-y-4">
				<UAlert color="warning" variant="subtle" icon="i-lucide-link-2-off" :title="t('join.invalidTitle')" :description="t('join.invalidHelp')" />
				<UButton to="/login" color="neutral" variant="outline" block>
					{{ t('join.signIn') }}
				</UButton>
			</div>
			<div v-else class="space-y-4">
				<p class="text-muted">
					{{ options?.sso ? (passwordLogin ? t('join.introWithSso') : t('join.ssoOnlyIntro')) : t('join.intro') }}
				</p>
				<UFormField v-if="isNew" :label="t('preferences.timeZone')" name="timeZone">
					<TimeZoneSelect v-model="timeZone" />
				</UFormField>
				<template v-if="options?.sso">
					<UButton block color="neutral" variant="outline" icon="i-lucide-key-round" :loading="ssoLoading" :disabled="awaitingZone" @click="continueWithSso">
						{{ t('join.sso', { name: options.sso.name }) }}
					</UButton>
					<UAlert v-if="error && !passwordLogin" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
					<USeparator v-if="passwordLogin" :label="t('login.or')" />
				</template>
				<form v-if="passwordLogin" class="space-y-4" @submit.prevent="submit">
					<input type="text" name="username" autocomplete="username" :value="userName" hidden>
					<UFormField :label="t('password.new')" name="password" :help="t('password.newHelp')">
						<UInput v-model="password" type="password" autocomplete="new-password" required minlength="12" class="w-full" autofocus />
					</UFormField>
					<UFormField :label="t('password.confirm')" name="confirm">
						<UInput v-model="confirm" type="password" autocomplete="new-password" required class="w-full" />
					</UFormField>
					<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
					<UButton type="submit" block :loading="loading" :disabled="awaitingZone">
						{{ t('join.submit') }}
					</UButton>
				</form>
			</div>
		</UCard>
	</main>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ layout: false })

const { t } = useI18n()

const token = ref('')
const userName = ref<string | null>(null)
const isNew = ref(false)
const timeZone = ref<string | null>()
const awaitingZone = computed(() => isNew.value && timeZone.value === undefined)
const invalid = ref(false)
const checking = ref(true)
const password = ref('')
const confirm = ref('')
const error = ref<string | null>(null)
const loading = ref(false)
const ssoLoading = ref(false)
const { data: options } = await useAsyncData('sign-in-options', () => Api.getSignInOptions().then(r => r.data))
const passwordLogin = computed(() => options.value?.passwordLogin ?? true)

onMounted(async () => {
	token.value = window.location.hash.slice(1)
	history.replaceState(history.state, '', window.location.pathname)
	try {
		const { data } = await Api.checkAccountSetup({ body: { token: token.value } })
		userName.value = data.userName
		isNew.value = data.isNew
	}
	catch {
		invalid.value = true
	}
	finally {
		checking.value = false
	}
})

async function continueWithSso() {
	if (awaitingZone.value) return
	error.value = null
	ssoLoading.value = true
	try {
		await Api.prepareAccountSetupSso({ body: { token: token.value, timeZone: isNew.value ? timeZone.value : undefined } })
		window.location.href = '/api/v1/auth/sso/start?intent=setup'
	}
	catch (e) {
		error.value = problemMessage(e)
		ssoLoading.value = false
	}
}

async function submit() {
	if (awaitingZone.value) return
	error.value = null
	if (password.value !== confirm.value) {
		error.value = t('password.mismatch')
		return
	}
	loading.value = true
	try {
		await Api.completeAccountSetup({ body: { token: token.value, password: password.value, timeZone: isNew.value ? timeZone.value : undefined } })
		useState<Me | null>('me').value = (await Api.getMe()).data
		await navigateTo('/')
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		loading.value = false
	}
}
</script>
