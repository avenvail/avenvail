<template>
	<UAlert
		v-if="status?.noticePending"
		color="info" variant="subtle" icon="i-lucide-shield-check"
		class="rounded-none" data-testid="update-intro"
		:title="t('updates.intro.title')"
	>
		<template #description>
			<p>{{ t('updates.intro.description') }}</p>
			<p class="mt-1 font-medium">
				{{ t('updates.intro.waiting') }}
			</p>
		</template>
		<template #actions>
			<UButton size="sm" :loading="switching && answer" :disabled="switching" data-testid="update-intro-keep" @click="choose(true)">
				{{ t('updates.intro.keep') }}
			</UButton>
			<UButton size="sm" color="neutral" variant="outline" :loading="switching && !answer" :disabled="switching" data-testid="update-intro-off" @click="choose(false)">
				{{ t('updates.intro.turnOff') }}
			</UButton>
		</template>
	</UAlert>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { status, load, switching, change } = useUpdateStatus()
const answer = ref(true)
onMounted(load)

function choose(enabled: boolean) {
	answer.value = enabled
	return change(enabled)
}
</script>
