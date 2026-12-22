<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('nav.preferences')" />
		<form class="space-y-4 max-w-lg" @submit.prevent="submit">
			<UFormField :label="t('preferences.timeZone')" name="timeZone" :help="t('preferences.timeZoneHelp')">
				<TimeZoneSelect v-model="timeZone" :disabled="saving" />
			</UFormField>
			<UButton type="submit" :loading="saving" :disabled="timeZone === me?.timeZone && !me?.timeZoneNoticePending">
				{{ t('common.save') }}
			</UButton>
		</form>
	</section>
</template>

<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const me = useState<Me | null>('me')
const timeZone = ref(me.value?.timeZone ?? null)
const { save, saving } = useSaveTimeZone()

async function submit() {
	if (await save(timeZone.value)) {
		toast.add({ title: t('preferences.saved'), color: 'success', icon: 'i-lucide-check' })
	}
}
</script>
