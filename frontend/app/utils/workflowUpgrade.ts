import type { WorkflowDefinition } from './workflow'

/** Mirror WorkflowDefinition.UpgradeDraft for editor history and the in-browser demo. */
export function upgradeWorkflowDefinition<T extends Pick<WorkflowDefinition, 'trigger' | 'options'> & { schemaVersion: number }>(definition: T): T {
	if (definition.schemaVersion !== 1) return definition
	const { options, trigger } = definition
	const upgraded = { ...definition, schemaVersion: 2 }
	if (options?.timeZone == null || options.timeZone === '') {
		upgraded.options = { ...options, timeZone: 'UTC' }
	}
	else if (options.timeZone !== 'UTC' && trigger.type.startsWith('avenvail.core.schedule@')
		&& (trigger.settings?.timeZone == null || trigger.settings.timeZone === '')) {
		upgraded.trigger = { ...trigger, settings: { ...trigger.settings, timeZone: 'UTC' } }
	}
	return upgraded
}
