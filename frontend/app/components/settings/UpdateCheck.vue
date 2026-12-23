<template>
	<div v-if="status" class="space-y-4" data-testid="update-check">
		<UAlert
			v-if="status.available"
			color="neutral" variant="subtle" icon="i-lucide-circle-arrow-up"
			:title="t('updates.notice', { version: status.available.version })"
			:description="t('updates.manual')"
			:actions="[
				{ label: t('updates.releaseNotes'), to: status.available.releaseUrl, target: '_blank', color: 'neutral', variant: 'outline' },
				{ label: t('updates.howTo'), to: docs('/getting-started/updating'), target: '_blank', color: 'neutral', variant: 'ghost' },
			]"
			data-testid="update-available"
		/>
		<div class="rounded-md border border-default p-4 space-y-2">
			<div class="flex items-start justify-between gap-4">
				<div class="space-y-1">
					<p class="font-medium text-highlighted">
						{{ t('updates.check.title') }}
					</p>
					<p class="text-sm text-muted">
						{{ t('updates.check.description') }}
					</p>
				</div>
				<USwitch
					v-if="!status.noticePending"
					:model-value="status.enabled" :loading="switching" :disabled="switching || !status.canChange"
					:aria-label="t('updates.check.title')" data-testid="update-check-enabled"
					@update:model-value="change"
				/>
			</div>
			<p class="text-meta text-muted" data-testid="update-check-state">
				{{ state }}
			</p>
			<AppUpdateCheckAnswer v-if="status.noticePending" />
		</div>
	</div>
</template>

<script setup lang="ts">
const { t } = useI18n()
const docs = useDocs()
const { status, load, switching, change } = useUpdateStatus()
onMounted(load)

const state = computed(() => {
	if (!status.value?.canChange) return t('updates.check.unavailable')
	if (!status.value.enabled) return t('updates.check.off')
	if (status.value.noticePending) return t('updates.check.pending')
	return status.value.checkedAt ? t('updates.check.last', { date: formatDate(status.value.checkedAt) }) : t('updates.check.never')
})
</script>
