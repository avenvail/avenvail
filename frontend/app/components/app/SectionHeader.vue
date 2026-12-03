<template>
	<div class="flex flex-wrap items-start gap-x-4 gap-y-3">
		<div class="min-w-0 flex-1 space-y-1">
			<h2 class="text-section text-highlighted">
				{{ title }}
			</h2>
			<p v-if="description" class="text-muted">
				<slot name="description">
					{{ description }}
				</slot>
			</p>
		</div>
		<slot />
	</div>
</template>

<script setup lang="ts">
defineProps<{ title: string, description?: string }>()
</script>
