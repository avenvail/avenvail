<template>
	<AccountMethodRow
		icon="i-lucide-key-round"
		:title="t('security.ssoTitle')"
		:description="sso.linked ? t('security.ssoLinked', { name: sso.name }) : t('security.ssoNotLinked', { name: sso.name })"
		:status="sso.linked ? t('security.ssoLinkedStatus') : t('security.ssoNotLinkedStatus')"
		:status-color="sso.linked ? 'success' : 'neutral'"
		testid="sso-row"
	>
		<template #actions>
			<UDropdownMenu v-if="sso.linked" :items="menu" :content="{ align: 'end' }">
				<UButton color="neutral" variant="outline" size="sm" trailing-icon="i-lucide-chevron-down" :loading="unlinking">
					{{ t('security.ssoManage') }}
				</UButton>
			</UDropdownMenu>
			<UButton v-else color="neutral" variant="outline" size="sm" @click="link">
				{{ t('security.ssoLink', { name: sso.name }) }}
			</UButton>
		</template>
		<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" class="mx-4 mb-3 w-auto" />
	</AccountMethodRow>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ sso: Api.SsoMethod, passwordLogin: boolean, hasPassword: boolean }>()
const emit = defineEmits<{ changed: [] }>()
const error = defineModel<string | null>('error', { default: null })

const { t } = useI18n()
const toast = useToast()
const identity = useIdentityConfirmation()
const unlinking = ref(false)

const menu = computed(() => [[
	{ label: t('security.ssoRelink'), icon: 'i-lucide-refresh-cw', onSelect: link },
	...(props.passwordLogin
		? [{
				label: t('security.ssoUnlink'),
				icon: 'i-lucide-unlink',
				disabled: !props.hasPassword,
				description: props.hasPassword ? undefined : t('security.ssoUnlinkNeedsPassword'),
				onSelect: unlink,
			}]
		: []),
]])

async function link() {
	error.value = null
	if (await identity.ensure()) await navigateTo('/api/v1/auth/sso/start?intent=link', { external: true })
}

async function unlink() {
	error.value = null
	unlinking.value = true
	try {
		const unlinked = await identity.run(() => Api.unlinkSso())
		if (!unlinked) return
		toast.add({ title: t('security.ssoUnlinkedToast'), color: 'success', icon: 'i-lucide-check' })
		emit('changed')
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		unlinking.value = false
	}
}
</script>
