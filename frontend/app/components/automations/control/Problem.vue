<template>
	<p v-if="text" class="mt-1 flex items-start gap-1 text-sm text-warning" data-testid="control-problem">
		<UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0 mt-0.5" />
		<span>{{ text }}</span>
	</p>
</template>

<script setup lang="ts">
defineProps<{ text?: string }>()
</script>
