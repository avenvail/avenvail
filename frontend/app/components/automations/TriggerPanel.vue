<template>
	<AutomationsInspectorSection v-if="nodeId === 'avenvail.core.webhook'" pref-key="trigger:webhook" :title="t('automations.webhook.title')" :help="t('automations.webhook.help')">
		<AutomationsWebhookUrl :workflow-id="workflow.id" :active="active" :readonly="readonly" />
	</AutomationsInspectorSection>
	<AutomationsInspectorSection v-else-if="nodeId === 'avenvail.core.schedule'" pref-key="trigger:schedule" :title="t('automations.schedule.title')">
		<div class="space-y-2 text-sm" data-testid="schedule-next">
			<p v-if="!override" class="text-muted" data-testid="schedule-zone">
				{{ t('automations.settings.zoneSource.workflow', { zone: label(workflowZone) }) }}
			</p>
			<p v-if="active && workflow.nextRunAt" class="text-default">
				<span class="text-muted">{{ t('automations.schedule.nextRun') }}</span>
				{{ nextRun }}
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
	<AutomationsInspectorSection v-else-if="nodeId === 'avenvail.core.email-received'" pref-key="trigger:email" :title="t('automations.mail.title')">
		<AutomationsMailStatus :active="active && triggeredByEmail(workflow.triggerType)" :enabled="active" :unpublished="workflow.draftChanged" :state="mail" @preview="emit('preview')" />
	</AutomationsInspectorSection>
</template>

<script setup lang="ts">
const props = defineProps<{
	nodeId: string | undefined
	workflow: WorkflowItem
	override: string | null
	workflowZone: string
	publishedZone: string
	mail: WorkflowMailState
	readonly?: boolean
}>()
const emit = defineEmits<{ preview: [] }>()
const { t, locale } = useI18n()
const { label } = useTimeZones()
const active = computed(() => props.workflow.enabled && props.workflow.publishedRevision !== null)
const nextRun = computed(() => {
	if (!props.workflow.nextRunAt) return ''
	const at = new Date(props.workflow.nextRunAt)
	try {
		return at.toLocaleString(locale.value, {
			year: 'numeric', month: 'long', day: 'numeric', hour: 'numeric', minute: '2-digit',
			timeZoneName: 'short', timeZone: props.publishedZone,
		})
	}
	catch {
		// The server may know a zone that the browser does not yet recognize.
		return at.toISOString()
	}
})
</script>
