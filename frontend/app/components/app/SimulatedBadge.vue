<template>
	<UTooltip v-if="shown" :text="t('demo.simulatedHelp')">
		<UBadge color="info" variant="subtle" size="sm" icon="i-lucide-flask-conical" data-testid="simulated-badge">
			{{ t('demo.simulated') }}
		</UBadge>
	</UTooltip>
</template>

<script setup lang="ts">
const props = defineProps<{ node: { id: string, kind: string, externalProcessing: boolean, externalMutation: boolean, resourceClass: string } | null | undefined }>()
const { t } = useI18n()
const { demo } = useRuntimeConfig().public
const shown = computed(() => demo && simulatedInDemo(props.node))
</script>
