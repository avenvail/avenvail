<template>
	<AutomationsInspectorSection v-if="nodeId === 'avenvail.core.webhook'" pref-key="trigger:webhook" :title="t('automations.webhook.title')" :help="t('automations.webhook.help')">
		<AutomationsWebhookUrl :workflow-id="workflow.id" :active="active" :readonly="readonly" />
	</AutomationsInspectorSection>
	<AutomationsInspectorSection v-else-if="nodeId === 'avenvail.core.schedule'" pref-key="trigger:schedule" :title="t('automations.schedule.title')">
		<div class="space-y-2 text-sm" data-testid="schedule-next">
			<p v-if="active && workflow.nextRunAt" class="text-default">
				<span class="text-muted">{{ t('automations.schedule.nextRun') }}</span>
				{{ formatDate(workflow.nextRunAt) }}
			</p>
			<p v-else-if="active" class="text-muted">
				{{ t('automations.schedule.none') }}
			</p>
			<p v-else class="text-muted">
				{{ t('automations.schedule.notActive') }}
			</p>
			<p v-if="active && workflow.draftChanged" class="text-muted">
				{{ t('automations.schedule.unpublished') }}
			</p>
		</div>
	</AutomationsInspectorSection>
</template>

<script setup lang="ts">
const props = defineProps<{ nodeId: string | undefined, workflow: WorkflowItem, readonly?: boolean }>()
const { t } = useI18n()
const active = computed(() => props.workflow.enabled && props.workflow.publishedRevision !== null)
</script>
