<template>
	<UModal v-model:open="open" :title="hasPassword ? t('password.title') : t('security.setPasswordTitle')" :description="hasPassword ? t('password.intro') : t('security.setPasswordIntro')">
		<template #body>
			<form id="password-form" class="space-y-4" @submit.prevent="save">
				<input type="text" name="username" autocomplete="username" :value="userName" hidden>
				<UFormField v-if="hasPassword" :label="t('password.current')" name="currentPassword">
					<UInput v-model="currentPassword" type="password" autocomplete="current-password" required class="w-full" autofocus />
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
			</form>
		</template>
		<template #footer>
			<div class="flex w-full justify-end gap-2">
				<UButton color="neutral" variant="ghost" @click="open = false">
					{{ t('common.cancel') }}
				</UButton>
				<UButton type="submit" form="password-form" :loading="loading">
					{{ hasPassword ? t('password.submit') : t('security.setPasswordSubmit') }}
				</UButton>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ hasPassword: boolean, userName?: string }>()
const emit = defineEmits<{ changed: [] }>()
const open = defineModel<boolean>('open', { required: true })

const { t } = useI18n()
const toast = useToast()
const identity = useIdentityConfirmation()

const currentPassword = ref('')
const newPassword = ref('')
const confirm = ref('')
const revokeTokens = ref(false)
const error = ref<string | null>(null)
const loading = ref(false)

watch(open, (value) => {
	if (!value) return
	currentPassword.value = newPassword.value = confirm.value = ''
	revokeTokens.value = false
	error.value = null
})

async function save() {
	error.value = null
	if (newPassword.value !== confirm.value) {
		error.value = t('password.mismatch')
		return
	}
	const first = !props.hasPassword
	loading.value = true
	try {
		const changed = await identity.run(() => Api.changePassword({
			body: { currentPassword: first ? null : currentPassword.value, newPassword: newPassword.value, revokeTokens: revokeTokens.value },
		}))
		if (!changed) return
		open.value = false
		toast.add(first
			? { title: t('security.passwordSet'), color: 'success', icon: 'i-lucide-check' }
			: { title: t('password.changed'), description: t('password.changedDescription'), color: 'success', icon: 'i-lucide-check' })
		emit('changed')
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		loading.value = false
	}
}
</script>
