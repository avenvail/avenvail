<template>
	<template v-if="update && !update.dismissed">
		<AppIconButton
			v-if="collapsed"
			:to="update.releaseUrl" external target="_blank" block square icon="i-lucide-circle-arrow-up"
			:label="t('updates.availableVersion', { version: update.version })"
			data-testid="update-notice"
		/>
		<div v-else class="flex items-center gap-1" data-testid="update-notice">
			<UTooltip :text="t('updates.availableVersion', { version: update.version })">
				<UButton
					:to="update.releaseUrl" external target="_blank" color="neutral" variant="ghost" icon="i-lucide-circle-arrow-up"
					class="min-w-0 flex-1" :label="t('updates.available')"
					:aria-label="t('updates.availableVersion', { version: update.version })"
				/>
			</UTooltip>
			<AppIconButton icon="i-lucide-x" size="sm" :label="t('updates.dismiss')" :disabled="busy" data-testid="update-dismiss" @click="hide(update.version)" />
		</div>
	</template>
</template>

<script setup lang="ts">
defineProps<{ collapsed?: boolean }>()

const { t } = useI18n()
const notifyError = useErrorToast()
const { status, load, dismiss } = useUpdateStatus()
const update = computed(() => status.value?.available)
const busy = ref(false)
onMounted(load)

async function hide(version: string) {
	busy.value = true
	try {
		await dismiss(version)
	}
	catch (e) {
		notifyError(t('updates.dismissError'), e)
	}
	finally {
		busy.value = false
	}
}
</script>
