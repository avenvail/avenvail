<template>
	<div class="space-y-6">
		<AppSectionHeader :title="t('authentication.title')" :description="t('authentication.intro')" />
		<SettingsSsoOverview v-if="config" :config="config" />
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
const { data: config, error, status, refresh } = await useAsyncData('sso-configuration', () => Api.getSsoConfiguration().then(r => r.data))
</script>
