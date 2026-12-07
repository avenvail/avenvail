<template>
	<section v-if="config" class="space-y-4" data-testid="sso-server">
		<div class="space-y-1">
			<h2 class="text-subsection text-highlighted">
				{{ t('ssoServer.title') }}
			</h2>
			<p class="text-muted text-pretty">
				{{ config.enabled ? t('ssoServer.onIntro', { name: config.displayName }) : t('ssoServer.offIntro') }}
			</p>
		</div>

		<dl v-if="config.enabled" class="grid gap-x-6 gap-y-2 sm:grid-cols-[auto_1fr] max-w-2xl" data-testid="sso-server-settings">
			<template v-for="row in rows" :key="row.label">
				<dt class="text-muted">
					{{ row.label }}
				</dt>
				<dd class="min-w-0 break-all">
					{{ row.value }}
				</dd>
			</template>
		</dl>

		<div class="space-y-4 max-w-2xl">
			<UFormField :label="t('ssoServer.callbackUrl')" :help="t('ssoServer.callbackUrlHelp')">
				<AppCopyField :value="config.callbackUrl" :label="t('ssoServer.callbackUrl')" :copy-label="t('ssoServer.copyCallbackUrl')" testid="sso-callback-url" />
			</UFormField>
			<UFormField v-if="config.enabled" :label="t('ssoServer.signInUrl')" :help="t('ssoServer.signInUrlHelp')">
				<AppCopyField :value="config.signInUrl" :label="t('ssoServer.signInUrl')" :copy-label="t('ssoServer.copySignInUrl')" />
			</UFormField>
		</div>

		<p class="text-meta text-muted text-pretty">
			{{ config.enabled ? t('ssoServer.changeHint') : t('ssoServer.setupHint') }}
		</p>
		<AppDocsLink path="/self-hosting/single-sign-on" :label="config.enabled ? t('ssoServer.docs') : t('ssoServer.setupDocs')" />
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const { data: config } = await useAsyncData('sso-configuration', () => Api.getSsoConfiguration().then(r => r.data))

const rows = computed(() => {
	const c = config.value
	if (!c?.enabled) return []
	return [
		{ label: t('ssoServer.authority'), value: c.authority },
		{ label: t('ssoServer.clientId'), value: c.clientId },
		{ label: t('ssoServer.client'), value: c.clientSecretSet ? t('ssoServer.confidential') : t('ssoServer.public') },
		{ label: t('ssoServer.scopes'), value: c.scopes.join(' ') },
		{ label: t('ssoServer.newUsers'), value: c.autoCreateUsers ? t('ssoServer.autoCreate') : t('ssoServer.inviteOnly') },
		{ label: t('ssoServer.allowedGroups'), value: c.allowedGroups.length ? c.allowedGroups.join(', ') : t('ssoServer.anyGroup') },
		{ label: t('ssoServer.passwordLogin'), value: c.passwordLogin ? t('ssoServer.passwordOn') : t('ssoServer.passwordOff') },
		{ label: t('ssoServer.linkedUsers'), value: t('ssoServer.linkedCount', { n: c.linkedUsers }, c.linkedUsers) },
	]
})
</script>
