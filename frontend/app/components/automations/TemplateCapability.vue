<template>
	<UBadge :icon="capabilityIcon(capability)" color="neutral" variant="subtle" :size="size ?? 'sm'" :data-testid="`template-capability-${capability}`">
		{{ capabilityLabel(capability) }}
	</UBadge>
</template>

<script setup lang="ts">
defineProps<{ capability: string, size?: 'sm' | 'md' }>()

const { capabilityLabel } = useTemplateCapabilities()
</script>
