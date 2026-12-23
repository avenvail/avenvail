<template>
	<div class="flex flex-wrap gap-1.5">
		<UButton size="sm" :loading="switching && answer" :disabled="switching" data-testid="update-intro-keep" @click="choose(true)">
			{{ t('updates.intro.keep') }}
		</UButton>
		<UButton size="sm" color="neutral" variant="outline" :loading="switching && !answer" :disabled="switching" data-testid="update-intro-off" @click="choose(false)">
			{{ t('updates.intro.turnOff') }}
		</UButton>
	</div>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { switching, change } = useUpdateStatus()
const answer = ref(true)

function choose(enabled: boolean) {
	answer.value = enabled
	return change(enabled)
}
</script>
