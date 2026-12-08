<template>
	<div class="space-y-6">
		<AppSectionHeader :title="t('authentication.title')" :description="t('authentication.intro')" />
		<template v-if="config">
			<SettingsSsoOverview :config="config.sso" />
			<SettingsTrustedHeaderOverview :config="config.proxy" />
		</template>
		<UAlert
			v-else-if="error"
			color="error"
			variant="subtle"
			icon="i-lucide-circle-alert"
			:title="t('authentication.loadError')"
			:description="problemMessage(error)"
			:actions="[{ label: t('common.retry'), color: 'neutral', variant: 'outline', loading: status === 'pending', onClick: () => refresh() }]"
			data-testid="authentication-error"
		/>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ admin: true })

const { t } = useI18n()
const { data: config, error, status, refresh } = await useAsyncData('authentication-configuration', async () => {
	const [sso, proxy] = await Promise.all([Api.getSsoConfiguration(), Api.getTrustedHeaderConfiguration()])
	return { sso: sso.data, proxy: proxy.data }
})
</script>
