<template>
	<UBadge :icon="capabilityIcon(capability)" color="neutral" variant="subtle" :size="size ?? 'sm'" :data-testid="`template-capability-${capability}`">
		{{ capabilityName(capability) }}
	</UBadge>
</template>

<script setup lang="ts">
defineProps<{ capability: string, size?: 'sm' | 'md' }>()

const { t, te } = useI18n()

function capabilityName(capability: string) {
	const key = `automations.templates.capabilities.${capability}`
	return te(key, 'en') ? t(key) : capability
}
</script>
