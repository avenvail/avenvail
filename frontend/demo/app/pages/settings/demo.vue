<template>
	<div class="max-w-2xl space-y-4" data-testid="demo-unavailable">
		<UAlert color="info" variant="subtle" icon="i-lucide-flask-conical" :title="t('demo.settingsTitle')" :description="t('demo.settingsBody')" />
		<div class="flex flex-wrap gap-2">
			<UButton to="/settings/tags" color="neutral" variant="outline" icon="i-lucide-tags">
				{{ t('demo.settingsTags') }}
			</UButton>
			<UButton :to="`${docsUrl}/getting-started/installation`" target="_blank" color="neutral" variant="outline" trailing-icon="i-lucide-arrow-up-right">
				{{ t('demo.publicPage.install') }}
			</UButton>
		</div>
	</div>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { docsUrl } = useRuntimeConfig().public
</script>
