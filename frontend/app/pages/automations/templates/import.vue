<template>
	<UDashboardPanel id="workflow-template-import">
		<template #header>
			<UDashboardNavbar :title="imported?.item.name ?? t('automations.templates.title')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<UBreadcrumb :items="[{ label: t('nav.workflows'), to: '/automations' }, { label: t('automations.templates.title'), to: '/automations/templates' }, { label: imported?.item.name ?? '' }]" />
			<AutomationsTemplateDetail v-if="imported" :template="imported.item" :imported="imported.document" />
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
const { t } = useI18n()
const imported = useImportedTemplate()

if (!imported.value) {
	await navigateTo('/automations/templates', { replace: true })
}

useHead({ title: () => imported.value?.item.name ?? t('automations.templates.title') })
</script>
