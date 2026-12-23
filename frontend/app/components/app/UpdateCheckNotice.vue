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
			<AppUpdateCheckAnswer />
		</template>
	</UAlert>
</template>

<script setup lang="ts">
const { t } = useI18n()
const { status, load } = useUpdateStatus()
onMounted(load)
</script>
