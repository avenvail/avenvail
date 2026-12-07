<template>
	<div class="space-y-6">
		<AppSectionHeader :title="t('authentication.title')" :description="t('authentication.intro')" />
		<SettingsSsoOverview v-if="config" :config="config" />
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ admin: true })

const { t } = useI18n()
const { data: config } = await useAsyncData('sso-configuration', () => Api.getSsoConfiguration().then(r => r.data))
</script>
