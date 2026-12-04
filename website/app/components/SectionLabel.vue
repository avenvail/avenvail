<template>
	<p class="flex items-center gap-3 font-mono text-xs tracking-wide text-muted uppercase">
		<span class="text-primary">{{ index }}</span>
		<span class="h-px w-8 bg-(--ui-border-accented)" aria-hidden="true" />
		<slot />
	</p>
</template>

<script setup lang="ts">
defineProps<{ index: string }>()
</script>
