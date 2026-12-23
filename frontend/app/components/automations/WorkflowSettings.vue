<template>
	<div class="max-w-2xl w-full space-y-6" data-testid="workflow-settings-panel">
		<div>
			<h2 class="text-highlighted font-semibold">
				{{ t('automations.settings.title') }}
			</h2>
			<p class="text-sm text-muted">
				{{ t('automations.settings.description') }}
			</p>
		</div>

		<UFormField :label="t('automations.name')">
			<UInput v-model="name" maxlength="100" class="w-full" data-testid="settings-name" @blur="commitName" @keydown.enter.prevent="commitName" />
		</UFormField>

		<section class="space-y-2">
			<USwitch
				:model-value="workflow.enabled"
				:disabled="workflow.publishedRevision === null || toggling"
				:label="t('automations.active.label')"
				:description="workflow.publishedRevision === null ? t('automations.active.needsPublish') : t('automations.active.help', { n: workflow.publishedRevision })"
				data-testid="settings-enabled"
				@update:model-value="emit('setEnabled', $event)"
			/>
		</section>

		<section v-if="assistantsOn || workflow.allowAssistants" class="space-y-2 border-t border-default pt-5" data-testid="settings-assistants">
			<USwitch
				:model-value="workflow.allowAssistants ?? false"
				:disabled="allowing"
				:label="t('automations.settings.assistants.label')"
				:description="t('automations.settings.assistants.help')"
				data-testid="settings-allow-assistants"
				@update:model-value="emit('setAllowAssistants', $event)"
			/>
			<p class="text-sm text-muted" data-testid="settings-assistants-warning">
				{{ t('automations.settings.assistants.warning') }}
			</p>
		</section>

		<section class="space-y-4 border-t border-default pt-5">
			<div>
				<h3 class="text-sm font-medium text-highlighted">
					{{ t('automations.settings.runOptions') }}
				</h3>
				<p class="text-sm text-muted">
					{{ t('automations.settings.runOptionsHelp') }}
				</p>
			</div>
			<UFormField :label="t('automations.settings.concurrency')" :help="t('automations.settings.concurrencyHelp')" :error="optionError('maxConcurrentRuns')" data-testid="option-maxConcurrentRuns">
				<UInputNumber
					:model-value="(options.maxConcurrentRuns as number | undefined) ?? 4"
					:min="1"
					:max="20"
					class="w-40"
					@update:model-value="setOption('maxConcurrentRuns', $event === 4 ? undefined : $event)"
				/>
			</UFormField>
			<UFormField v-if="workflow.kind === 'intake'" :label="t('automations.settings.onFailure.label')" :help="t('automations.settings.onFailure.help')" :error="optionError('onFailure')" data-testid="option-onFailure">
				<template #hint>
					<AppDocsLink path="/automations/quarantine#failure-policies" />
				</template>
				<USelect
					:model-value="(options.onFailure as string | undefined) ?? 'quarantine'"
					:items="failureItems"
					class="w-full"
					@update:model-value="setOption('onFailure', $event === 'quarantine' ? undefined : $event)"
				/>
			</UFormField>
			<UAlert
				v-if="workflow.kind === 'intake' && options.onFailure === 'save-received'"
				color="warning"
				variant="subtle"
				icon="i-lucide-triangle-alert"
				:description="t('automations.settings.onFailure.saveReceivedWarning')"
				data-testid="save-received-warning"
			/>
			<UFormField :label="t('automations.settings.history.label')" :help="startsFromEmail(definition) ? t('automations.settings.history.emailHelp') : undefined" :error="optionError('history')" data-testid="option-history">
				<USelect
					:model-value="(options.history as string | undefined) ?? defaultHistory(definition)"
					:items="historyItems"
					class="w-full"
					@update:model-value="setOption('history', $event === defaultHistory(definition) ? undefined : $event)"
				/>
			</UFormField>
			<UFormField :label="t('automations.settings.fieldWrites.label')" :help="t('automations.settings.fieldWrites.help')" :error="optionError('fieldWrites')" data-testid="option-fieldWrites">
				<template #hint>
					<AppDocsLink path="/reference/steps#set-field" />
				</template>
				<USelect
					:model-value="(options.fieldWrites as string | undefined) ?? 'keep-user-values'"
					:items="fieldWriteItems"
					class="w-full"
					@update:model-value="setOption('fieldWrites', $event === 'keep-user-values' ? undefined : $event)"
				/>
			</UFormField>
			<UFormField :label="t('automations.settings.timeZone')" :help="t('automations.settings.timeZoneHelp')" :error="optionError('timeZone')" data-testid="option-timeZone">
				<TimeZoneSelect
					:model-value="zone"
					inherit="account"
					:inherit-zone="inheritedZone.id"
					@update:model-value="emit('setZone', $event)"
				/>
				<p v-if="!zone" class="mt-2 text-sm text-muted" data-testid="workflow-zone">
					{{ t(`automations.settings.zoneSource.${inheritedZone.source}`, { zone: label(inheritedZone.id) }) }}
				</p>
			</UFormField>
		</section>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{
	workflow: WorkflowItem
	definition: WorkflowDefinition
	zone: string | null
	inheritedZone: Api.ZoneItem
	issues: ValidationIssue[]
	toggling: boolean
	allowing?: boolean
}>()
const emit = defineEmits<{ rename: [name: string], setEnabled: [enabled: boolean], setAllowAssistants: [allowed: boolean], setOptions: [options: Record<string, unknown> | undefined], setZone: [zone: string | null], change: [] }>()
const { t } = useI18n()
const { label } = useTimeZones()

const { data: assistantStatus } = useAsyncData('assistant-status', () => Api.getAssistantStatus().then(r => r.data).catch(() => null))
const assistantsOn = computed(() => assistantStatus.value?.enabled === true)

const name = ref(props.workflow.name)
watch(() => props.workflow.name, (value) => { name.value = value })

function commitName() {
	const next = name.value.trim()
	if (next && next !== props.workflow.name) emit('rename', next)
}

const options = computed(() => props.definition.options ?? {})

function setOption(key: string, value: unknown) {
	const next = { ...options.value }
	if (value === undefined || value === null || value === '') delete next[key]
	else next[key] = value
	emit('setOptions', Object.keys(next).length ? next : undefined)
	emit('change')
}

function optionError(key: string) {
	return props.issues.find(i => !i.stepId && i.path === `/options/${key}` && i.severity === 'error')?.message
}

const historyItems = computed(() => ['standard', 'minimal', 'failures'].map(value => ({
	value,
	label: t(`automations.settings.history.${value}`),
	description: t(`automations.settings.history.${value}Help`),
})))

const fieldWriteItems = computed(() => ['keep-user-values', 'overwrite', 'if-empty', 'fail-if-set'].map(value => ({
	value,
	label: t(`automations.settings.fieldWrites.${value}`),
	description: t(`automations.settings.fieldWrites.${value}Help`),
})))

const failureItems = computed(() => ['quarantine', 'discard', 'save-received'].map(value => ({
	value,
	label: t(`automations.settings.onFailure.${value}`),
	description: t(`automations.settings.onFailure.${value}Help`),
})))
</script>
