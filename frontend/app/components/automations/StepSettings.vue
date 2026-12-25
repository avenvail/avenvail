<template>
	<div class="flex-1 flex flex-col min-h-0 h-full" data-testid="step-settings">
		<header class="sticky top-0 z-10 bg-default border-b border-default flex items-center gap-2 px-4 py-3">
			<UIcon :name="node?.icon || 'i-lucide-puzzle'" class="size-5 shrink-0 text-muted" />
			<div class="min-w-0 flex-1">
				<UInput
					v-if="renaming"
					ref="nameInput"
					v-model="name"
					:placeholder="catalogue.nodeName(node, step.type)"
					:aria-label="t('automations.inspector.nameLabel')"
					maxlength="100"
					size="sm"
					class="w-full"
					data-testid="step-name"
					@keydown.enter.prevent="finishRename"
					@keydown.esc.prevent.stop="name = step.name ?? ''; renaming = false"
					@blur="finishRename"
				/>
				<h2 v-else class="font-medium text-highlighted truncate leading-5" data-testid="step-title" @dblclick="!trigger && !readonly && startRename()">
					{{ title }}
				</h2>
				<p v-if="subtitle && !renaming" class="text-meta text-muted truncate">
					{{ subtitle }}
				</p>
			</div>
			<UPopover v-if="!summaryOnly && (description || docsLink)" :content="{ align: 'end' }">
				<AppIconButton icon="i-lucide-circle-help" size="sm" :label="t('automations.inspector.help')" data-testid="step-help" />
				<template #content>
					<div class="p-3 max-w-72 space-y-2 text-sm">
						<p class="text-default">
							{{ description }}
						</p>
						<p v-if="details" class="text-muted" data-testid="step-details">
							{{ details }}
						</p>
						<p v-if="node && !isFirstParty(node.pluginId)" class="text-meta text-dimmed">
							{{ t('automations.providedBy', { plugin: node.pluginId }) }}
						</p>
						<ULink v-if="docsLink" :to="docsLink" target="_blank" class="inline-flex items-center gap-1 text-meta text-muted hover:text-highlighted">
							{{ t('automations.inspector.docs') }}
							<UIcon name="i-lucide-external-link" class="size-3" />
						</ULink>
					</div>
				</template>
			</UPopover>
			<AppIconButton v-if="trigger && !readonly" icon="i-lucide-replace" size="sm" :label="t('automations.changeTrigger')" data-testid="change-trigger" @click="emit('changeTrigger')" />
			<UDropdownMenu v-else-if="!readonly" :items="actions" :content="{ align: 'end' }">
				<AppIconButton icon="i-lucide-ellipsis" size="sm" :label="t('automations.inspector.more')" data-testid="step-more" />
			</UDropdownMenu>
			<AppIconButton icon="i-lucide-x" size="sm" :label="t('automations.inspector.close')" data-testid="inspector-close" @click="emit('close')" />
		</header>

		<div class="flex-1 min-w-0 overflow-y-auto" data-testid="inspector-body">
			<template v-if="summaryOnly && node">
				<div class="px-4 pt-3 pb-4 space-y-3 border-b border-default">
					<p v-if="description" class="text-sm text-muted" data-testid="step-description">
						{{ description }}
					</p>
					<p v-if="details" class="text-meta text-muted" data-testid="step-details">
						{{ details }}
					</p>
					<UButton
						icon="i-lucide-sliders-horizontal"
						block
						:label="t('automations.configure.action')"
						data-testid="step-configure"
						@click="emit('configure')"
					/>
					<UAlert
						v-for="(issue, i) in stepIssues"
						:key="i"
						:color="issue.severity === 'error' ? 'error' : 'warning'"
						variant="subtle"
						:icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
						:description="issue.message"
					/>
				</div>
				<AutomationsStepSummary :step="step" :source-label="sourceLabel" @edit="emit('configure', $event)" />
				<AutomationsInspectorSection
					:pref-key="`${node.id}:outputs`"
					:title="t('automations.outputs.title')"
					:summary="t('automations.outputs.count', outputs.length)"
					collapsible
					:configured="false"
				>
					<AutomationsStepOutputs :node="node" :step-id="step.id" :outputs="outputs" :test-step="testStep" :test-history="testHistory" />
				</AutomationsInspectorSection>
				<div v-if="external" class="px-4 py-3 border-t border-default">
					<AutomationsStepDisclosure :node="node" :settings="step.settings" :email="sendsEmail" />
				</div>
			</template>

			<template v-else>
				<div v-if="external || stepIssues.length || surface === 'both'" class="p-4 space-y-3">
					<UButton
						v-if="surface === 'both'"
						icon="i-lucide-sliders-horizontal"
						color="neutral"
						variant="outline"
						block
						:label="t('automations.configure.action')"
						data-testid="step-configure"
						@click="emit('configure')"
					/>
					<AutomationsStepDisclosure v-if="external && node" :node="node" :settings="step.settings" :email="sendsEmail" />
					<UAlert
						v-for="(issue, i) in stepIssues"
						:key="i"
						:color="issue.severity === 'error' ? 'error' : 'warning'"
						variant="subtle"
						:icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
						:description="issue.message"
					/>
				</div>

				<template v-if="node">
					<AutomationsInspectorSection v-if="ruleKey">
						<AutomationsControlConditionBuilder
							:rules="step.settings[ruleKey] as Record<string, unknown>[] | undefined"
							:match="step.settings.match as string | undefined"
							:schema="properties[ruleKey]!"
							:match-schema="matchSchema"
							:path="`/${ruleKey}`"
							:names="[ruleKey]"
							@update:rules="form.update(ruleKey!, $event)"
							@update:match="form.update('match', $event)"
						/>
					</AutomationsInspectorSection>
					<AutomationsInspectorSection v-if="caseKey">
						<AutomationsControlSwitchBuilder
							:cases="step.settings[caseKey] as SwitchCase[] | undefined"
							:value="step.settings.value"
							:schema="properties[caseKey]!"
							:value-schema="properties.value!"
							:path="`/${caseKey}`"
							:names="[caseKey]"
							@update:cases="form.update(caseKey!, $event)"
							@update:value="form.update('value', $event)"
						/>
					</AutomationsInspectorSection>

					<template v-for="section in sections" :key="section.id">
						<AutomationsInspectorSection
							v-if="section.kind !== 'advanced' && visible(section.fields).length"
							:pref-key="`${node.id}:${section.id}`"
							:title="sectionTitle(section)"
							:help="section.group ? catalogue.groupHelp(node, section.group) : undefined"
							:summary="summary(section)"
							:collapsible="section.group?.collapsible ?? false"
							:configured="configured(section.fields)"
							:errors="fieldIssues(section.fields)"
							:reveal="strict"
						>
							<AutomationsStepFields :section="section" />
						</AutomationsInspectorSection>
					</template>

					<div v-if="demo && trigger && !triggerLiveInDemo(node.id)" class="px-4 pt-4">
						<UAlert color="info" variant="subtle" icon="i-lucide-flask-conical" :title="t('demo.trigger.title')" :description="t('demo.trigger.body')" data-testid="demo-trigger-notice" />
					</div>

					<p v-if="!hasSettings && trigger" class="px-4 pt-4 text-sm text-muted">
						{{ t('automations.noSettings') }}
					</p>

					<slot v-if="trigger" name="trigger" />

					<AutomationsInspectorSection
						v-if="!trigger"
						:pref-key="`${node.id}:outputs`"
						:title="t('automations.outputs.title')"
						:summary="t('automations.outputs.count', outputs.length)"
						collapsible
						:configured="!!testStep"
					>
						<AutomationsStepOutputs :node="node" :step-id="step.id" :outputs="outputs" :test-step="testStep" :test-history="testHistory" />
					</AutomationsInspectorSection>
				</template>

				<AutomationsInspectorSection
					v-if="!trigger"
					pref-key="advanced"
					:title="t('automations.advanced')"
					collapsible
					:errors="advancedErrors + fieldIssues(advancedFields)"
					:reveal="true"
					data-testid="advanced"
				>
					<AutomationsStepFields v-if="advancedSection && visible(advancedFields).length" :section="advancedSection" />
					<UFormField :label="t('automations.onError.label')" :help="t(`automations.onError.${step.onError ?? 'fail'}Help`)">
						<USelect :model-value="step.onError ?? 'fail'" :items="onErrorItems" :disabled="readonly" class="w-full" data-testid="on-error" @update:model-value="setOnError($event as OnError)" />
					</UFormField>
					<UFormField :label="t('automations.inspector.stepId')" :help="t('automations.inspector.stepIdHelp', { id: step.id })">
						<p class="font-mono text-sm text-default" data-testid="step-id">
							{{ step.id }}
						</p>
					</UFormField>
				</AutomationsInspectorSection>
			</template>
		</div>
	</div>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

const props = defineProps<{
	step: StepDefinition
	node: NodeItem | undefined
	trigger: boolean
	choices: ValueChoice[]
	issues: ValidationIssue[]
	suggested: Set<string>
	readonly: boolean
	singlePort: boolean
	workflowKind: string
	/** The workflow's time zone, which reads saved instants as days. UTC when unset. */
	timeZone?: string
	scheduleZone?: StepFormProps['scheduleZone']
	strict: boolean
	outputs: NodeOutput[]
	testStep?: StepItem
	testHistory: HistoryItem[]
	sourceLabel: (source: string) => string
	sourceIcon: (source: string) => string | undefined
	/** Whose email the step reads, directly or through earlier steps: the one that started the run, or the one a file came from. */
	sendsEmail?: 'run' | 'file'
	usages?: (output: string, value: string) => string[]
	renameBranch?: (from: string, to: string, stillUsed: boolean) => void
}>()
const emit = defineEmits<{
	change: []
	unsuggest: [path: string]
	touch: [path: string]
	rename: [name: string]
	changeTrigger: []
	duplicate: []
	remove: []
	close: []
	configure: [focus?: string]
	test: []
}>()

const { t } = useI18n()
const { demo } = useRuntimeConfig().public
const catalogue = useWorkflowNodes()
const docs = useDocs()

const form = useStepForm(props, {
	change: () => emit('change'),
	unsuggest: path => emit('unsuggest', path),
	touch: path => emit('touch', path),
})
provide('workflow-step-form', form)
const { sections, visible, ruleKey, caseKey, matchSchema, properties, fieldIssues, configured, sectionTitle, summary, stepIssues, external, surface, setOnError } = form

const renaming = ref(false)
const nameInput = ref<{ inputRef?: HTMLInputElement } | null>(null)
const name = ref(props.step.name ?? '')
watch(() => props.step.id, () => { name.value = props.step.name ?? '' })

function startRename() {
	renaming.value = true
	nextTick(() => nameInput.value?.inputRef?.select())
}

function finishRename() {
	renaming.value = false
	emit('rename', name.value)
}

const actions = computed<DropdownMenuItem[][]>(() => [[
	{ label: t('automations.inspector.rename'), icon: 'i-lucide-pencil', onSelect: startRename },
	{ label: t('automations.duplicate'), icon: 'i-lucide-copy-plus', onSelect: () => emit('duplicate') },
], [
	{ label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => emit('remove') },
]])

const onErrorItems = computed(() => (['fail', 'continue', 'route'] as OnError[])
	.filter(v => v !== 'continue' || props.singlePort)
	.map(v => ({ label: t(`automations.onError.${v}`), value: v })))

const advancedErrors = computed(() => props.issues.filter(i => i.severity === 'error' && i.path === '/onError').length)
const title = computed(() => props.trigger ? catalogue.nodeName(props.node, props.step.type) : props.step.name || catalogue.nodeName(props.node, props.step.type))
const subtitle = computed(() => props.trigger ? t('automations.trigger') : props.step.name ? catalogue.nodeName(props.node, props.step.type) : '')
const description = computed(() => catalogue.nodeDescription(props.node))
const details = computed(() => catalogue.nodeDetails(props.node))
const docsLink = computed(() => props.node && isFirstParty(props.node.pluginId) ? docs(`/reference/steps#${slug(catalogue.nodeName(props.node))}`) : undefined)

function slug(text: string) {
	return text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
}

const summaryOnly = computed(() => surface.value === 'expanded')
const advancedSection = computed(() => sections.value.find(s => s.kind === 'advanced'))
const advancedFields = computed(() => advancedSection.value?.fields ?? [])
const hasSettings = computed(() => sections.value.some(s => s.fields.length) || !!ruleKey.value || !!caseKey.value)
</script>
