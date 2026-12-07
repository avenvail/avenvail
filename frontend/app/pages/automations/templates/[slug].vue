<template>
	<UDashboardPanel id="workflow-template">
		<template #header>
			<UDashboardNavbar :title="item?.name ?? t('automations.templates.title')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<UBreadcrumb :items="[{ label: t('nav.workflows'), to: '/automations' }, { label: t('automations.templates.title'), to: '/automations/templates' }, { label: item?.name ?? '' }]" />
			<UEmpty
				v-if="error"
				icon="i-lucide-layout-template"
				:title="t('automations.templates.notFound')"
				:description="problemMessage(error)"
				:actions="[{ label: t('automations.templates.back'), icon: 'i-lucide-arrow-left', color: 'neutral', variant: 'outline', to: '/automations/templates' }]"
				class="py-16"
				data-testid="template-not-found"
			/>
			<AutomationsTemplateDetail v-else-if="item" :template="item" />
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
const { t } = useI18n()
const route = useRoute()
const { load } = useWorkflowTemplates()

const item = ref<TemplateItem | null>(null)
const error = ref<unknown>(null)

useHead({ title: () => item.value?.name ?? t('automations.templates.title') })

try {
	item.value = await load(String(route.params.slug))
}
catch (e) {
	error.value = e
}
</script>
