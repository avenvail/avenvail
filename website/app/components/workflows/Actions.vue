<template>
	<div class="flex flex-col gap-3 sm:flex-row">
		<UButton :href="`${links.demo}/automations/templates/${slug}`" icon="i-lucide-play" label="Open in demo" size="lg" class="justify-center font-semibold" />
		<UButton :href="`/workflows/${slug}/template.json`" :download="`${slug}.json`" icon="i-lucide-download" label="Download template" color="neutral" variant="outline" size="lg" class="justify-center" />
	</div>
</template>

<script setup lang="ts">
defineProps<{ slug: string }>()
const { links } = useAppConfig()
</script>
