<template>
	<UTooltip :text="label">
		<span
			role="img" :aria-label="label" :data-state="status.state" data-testid="file-automation"
			:class="overlay ? 'grid place-items-center size-7 rounded-md bg-default/90 shadow-sm ring ring-default' : 'inline-grid place-items-center shrink-0'"
		>
			<UIcon :name="look.icon" class="size-4" :class="look.color" />
		</span>
	</UTooltip>
</template>

<script setup lang="ts">
const props = defineProps<{ status: FileAutomationStatus, overlay?: boolean }>()

const { t } = useI18n()

const spinner = { icon: 'i-lucide-loader-circle', color: 'text-muted animate-spin motion-reduce:animate-none' }

const look = computed(() => ({
	running: spinner,
	processing: spinner,
	attention: { icon: 'i-lucide-hand', color: 'text-warning' },
	failed: { icon: 'i-lucide-circle-alert', color: 'text-error' },
})[props.status.state])

const label = computed(() => {
	const { state, running, processing, startsWhenProcessed } = props.status
	const parts = [
		state === 'running' ? t('files.automation.running', { n: running }, running) : state === 'processing' ? null : t(`files.automation.${state}`),
		processing?.length ? t('files.automation.processing', { names: processing.join(', ') }) : null,
		processing?.length && startsWhenProcessed ? t('files.automation.startsWhenProcessed') : null,
	]
	return parts.filter(Boolean).join(' ')
})
</script>
