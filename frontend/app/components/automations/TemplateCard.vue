<template>
	<NuxtLink
		:to="`/automations/templates/${template.slug}`"
		class="group flex flex-col gap-3 rounded-lg border border-default bg-default p-4 hover:bg-elevated/40 hover:border-accented focus-visible:outline-2 focus-visible:outline-primary transition-colors"
		:class="{ 'opacity-70': status === 'unavailable' }"
		:data-testid="`template-card-${template.slug}`"
	>
		<div class="flex items-start justify-between gap-2">
			<div class="size-9 rounded-md bg-primary/10 text-primary flex items-center justify-center shrink-0">
				<UIcon :name="templateIcon(template)" class="size-5" />
			</div>
			<span v-if="status !== 'ready'" class="inline-flex items-center gap-1 text-meta" :class="status === 'unavailable' ? 'text-muted' : 'text-warning'" data-testid="template-status">
				<UIcon :name="status === 'unavailable' ? 'i-lucide-circle-slash' : 'i-lucide-settings-2'" class="size-3.5" />
				{{ t(`automations.templates.status.${status}`) }}
			</span>
		</div>
		<div class="space-y-1 min-w-0">
			<p class="font-medium text-highlighted">
				{{ template.name }}
			</p>
			<p class="text-sm text-muted line-clamp-3">
				{{ template.description }}
			</p>
		</div>
		<div v-if="template.capabilities.length" class="flex flex-wrap gap-1 mt-auto">
			<AutomationsTemplateCapability v-for="capability in sortCapabilities(template.capabilities)" :key="capability" :capability="capability" />
		</div>
	</NuxtLink>
</template>

<script setup lang="ts">
defineProps<{ template: TemplateItem, status: TemplateStatus }>()

const { t } = useI18n()
</script>
