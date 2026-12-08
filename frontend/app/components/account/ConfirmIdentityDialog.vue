<template>
	<UModal :open="!!pending" :title="t('confirmIdentity.title')" :description="t('confirmIdentity.intro')" @update:open="v => { if (!v) settle(false) }">
		<template #body>
			<div class="space-y-4">
				<form v-if="methods?.password" id="confirm-identity" class="space-y-4" @submit.prevent="confirmPassword">
					<input type="text" name="username" autocomplete="username" :value="me?.name" hidden>
					<UFormField :label="t('password.current')" name="password">
						<UInput v-model="password" type="password" autocomplete="current-password" required class="w-full" autofocus />
					</UFormField>
					<UFormField v-if="methods.code" :label="t('twoFactor.codeOrRecovery')" name="code">
						<UInput v-model="code" autocomplete="one-time-code" required class="w-full" />
					</UFormField>
				</form>
				<p v-if="!methods?.password && !methods?.passkey && !methods?.sso && !methods?.proxy" class="text-muted text-pretty">
					{{ t('confirmIdentity.signInAgain') }}
				</p>
				<div v-if="methods?.passkey || methods?.sso || methods?.proxy" class="flex flex-wrap gap-2">
					<UButton v-if="methods.proxy" color="neutral" variant="outline" icon="i-lucide-shield-check" :loading="busy === 'proxy'" @click="confirmProxy">
						{{ t('confirmIdentity.proxy') }}
					</UButton>
					<UButton v-if="methods.passkey && passkeys" color="neutral" variant="outline" icon="i-lucide-fingerprint" :loading="busy === 'passkey'" @click="confirmPasskey">
						{{ t('confirmIdentity.passkey') }}
					</UButton>
					<UButton v-if="methods.sso" :href="ssoUrl" external color="neutral" variant="outline" icon="i-lucide-key-round">
						{{ t('confirmIdentity.sso', { name: methods.sso }) }}
					</UButton>
				</div>
				<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
			</div>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton color="neutral" variant="ghost" @click="settle(false)">
					{{ t('common.cancel') }}
				</UButton>
				<UButton v-if="methods?.password" type="submit" form="confirm-identity" :loading="busy === 'password'" :disabled="!password || (methods.code && !code.trim())">
					{{ t('confirmIdentity.confirm') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const me = useState<Me | null>('me')
const { pending, settle } = useIdentityConfirmation()

const methods = computed(() => pending.value?.methods)
const ssoUrl = '/api/v1/auth/sso/start?intent=confirm'
const password = ref('')
const code = ref('')
const error = ref<string | null>(null)
const busy = ref<'password' | 'passkey' | 'proxy' | null>(null)
const passkeys = ref(false)

onMounted(() => {
	passkeys.value = passkeysSupported()
})

watch(pending, () => {
	password.value = code.value = ''
	error.value = null
})

async function confirmPassword() {
	error.value = null
	busy.value = 'password'
	try {
		await Api.confirmIdentity({ body: { password: password.value, code: methods.value?.code ? code.value : null } })
		settle(true)
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		busy.value = null
	}
}

async function confirmProxy() {
	error.value = null
	busy.value = 'proxy'
	try {
		await Api.confirmIdentityWithProxy()
		settle(true)
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		busy.value = null
	}
}

async function confirmPasskey() {
	error.value = null
	busy.value = 'passkey'
	try {
		const { data: options } = await Api.getIdentityConfirmationPasskeyOptions()
		const credential = await getPasskey(options)
		await Api.confirmIdentityWithPasskey({ body: { credential } })
		settle(true)
	}
	catch (e) {
		if (!passkeyCanceled(e)) error.value = e instanceof DOMException ? t('passkeys.browserError') : problemMessage(e)
	}
	finally {
		busy.value = null
	}
}
</script>
