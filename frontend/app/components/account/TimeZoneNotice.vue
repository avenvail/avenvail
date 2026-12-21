<template>
	<UAlert
		v-if="detected && detected !== serverZone"
		color="info" variant="subtle" icon="i-lucide-globe"
		class="rounded-none" data-testid="time-zone-notice"
		:title="t('preferences.notice')" :description="t('preferences.noticeHelp', { zone: serverZone })"
	>
		<template #actions>
			<UButton size="sm" :disabled="saving" @click="save(detected)">
				{{ t('preferences.useDetected', { zone: detected }) }}
			</UButton>
			<UButton size="sm" color="neutral" variant="outline" :disabled="saving" @click="save(null)">
				{{ t('preferences.keepDefault') }}
			</UButton>
		</template>
	</UAlert>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { detected, serverZone } = useTimeZones()
const { saving, save } = useSaveTimeZone({ onlyIfUnset: true })
</script>
