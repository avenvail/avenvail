<template>
	<UModal
		v-model:open="dialogOpen"
		:title="title"
		:description="description || title"
		:ui="{
			content: 'w-[min(1040px,95vw)] max-w-none max-h-none sm:max-h-none divide-y-0 max-sm:w-screen max-sm:h-dvh max-sm:rounded-none max-sm:ring-0 overflow-hidden',
		}"
	>
		<template #content>
			<div class="flex flex-col min-h-[min(24rem,90dvh)] max-h-[min(760px,90dvh)] max-sm:h-full max-sm:max-h-none" data-testid="step-configure-dialog">
				<header class="shrink-0 flex items-start gap-3 px-6 pt-5 pb-3">
					<UIcon :name="node?.icon || 'i-lucide-puzzle'" class="size-5 shrink-0 text-muted mt-0.5" />
					<div class="min-w-0 flex-1">
						<h2 class="font-semibold text-highlighted truncate" data-testid="step-title">
							{{ title }}
						</h2>
						<p v-if="description" class="text-sm text-muted mt-0.5" data-testid="step-description">
							{{ description }}
						</p>
						<p v-if="details" class="text-meta text-muted mt-1 max-w-prose" data-testid="step-details">
							{{ details }}
						</p>
						<p v-if="node && !isFirstParty(node.pluginId)" class="text-meta text-dimmed mt-0.5">
							{{ t('automations.providedBy', { plugin: node.pluginId }) }}
						</p>
					</div>
					<UButton
						v-if="docsLink"
						:to="docsLink"
						target="_blank"
						icon="i-lucide-book-open"
						size="sm"
						color="neutral"
						variant="ghost"
						:label="t('automations.configure.docs')"
						class="max-sm:hidden"
						data-testid="step-docs"
					/>
					<AppIconButton icon="i-lucide-x" size="sm" :label="t('automations.configure.close')" data-testid="inspector-close" @click="dialogOpen = false" />
				</header>

				<UTabs
					v-model="tab"
					:items="tabs"
					variant="link"
					color="neutral"
					:unmount-on-hide="true"
					class="flex-1 min-h-0 gap-0"
					:ui="{ list: 'shrink-0 px-6 border-b border-default', trigger: 'px-0 me-5 pb-2.5', content: 'flex-1 min-h-0 overflow-y-auto' }"
					data-testid="configure-tabs"
				>
					<template #trailing="{ item }">
						<UIcon
							v-if="tabErrors[item.value as Tab]"
							name="i-lucide-circle-alert"
							class="size-4 text-error ms-1"
							:aria-label="t('automations.inspector.sectionErrors', tabErrors[item.value as Tab])"
							:data-testid="`tab-errors-${item.value}`"
						/>
					</template>

					<template #configuration>
						<div ref="body" class="px-6 pb-6" data-testid="configure-panel">
							<div v-if="stepIssues.length" class="pt-6 space-y-2">
								<UAlert
									v-for="(issue, i) in stepIssues"
									:key="i"
									:color="issue.severity === 'error' ? 'error' : 'warning'"
									variant="subtle"
									:icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
									:description="issue.message"
								/>
							</div>
							<section v-if="ruleKey && node" :id="anchor('rules')" class="py-6 border-b border-default last:border-b-0 space-y-4 scroll-mt-2" data-testid="section-rules">
								<div class="space-y-1">
									<h3 class="text-sm font-semibold text-highlighted">
										{{ t('automations.conditions.title') }}
									</h3>
									<p class="text-sm text-muted max-w-prose">
										{{ t('automations.conditions.help') }}
									</p>
								</div>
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
							</section>
							<section v-if="caseKey && node" :id="anchor('cases')" class="py-6 border-b border-default last:border-b-0 scroll-mt-2" data-testid="section-cases">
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
							</section>
							<section
								v-for="section in main"
								:id="anchor(section.id)"
								:key="section.id"
								class="py-6 border-b border-default last:border-b-0 space-y-4 scroll-mt-2"
								:data-testid="`section-${section.id}`"
							>
								<div class="space-y-1">
									<h3 class="flex items-center gap-2 text-sm font-semibold text-highlighted">
										{{ sectionName(section) }}
										<UIcon v-if="fieldIssues(section.fields)" name="i-lucide-circle-alert" class="size-4 text-error" :aria-label="t('automations.inspector.sectionErrors', fieldIssues(section.fields))" />
									</h3>
									<p v-if="sectionHelp(section)" class="text-sm text-muted max-w-prose">
										{{ sectionHelp(section) }}
									</p>
								</div>
								<AutomationsStepFields :section="section" />
							</section>
							<p v-if="!main.length && !ruleKey && !caseKey" class="py-6 text-sm text-muted">
								{{ t('automations.configure.nothingHere') }}
							</p>
						</div>
					</template>

					<template #advanced>
						<div ref="body" class="px-6 pb-6" data-testid="advanced-panel">
							<section
								v-for="section in advanced"
								:id="anchor(section.id)"
								:key="section.id"
								class="py-6 border-b border-default space-y-4 scroll-mt-2"
								:data-testid="`section-${section.id}`"
							>
								<div class="space-y-1">
									<h3 class="flex items-center gap-2 text-sm font-semibold text-highlighted">
										{{ sectionName(section) }}
										<UIcon v-if="fieldIssues(section.fields)" name="i-lucide-circle-alert" class="size-4 text-error" :aria-label="t('automations.inspector.sectionErrors', fieldIssues(section.fields))" />
									</h3>
									<p v-if="sectionHelp(section)" class="text-sm text-muted max-w-prose">
										{{ sectionHelp(section) }}
									</p>
								</div>
								<AutomationsStepFields :section="section" />
							</section>
							<section :id="anchor('advanced')" class="py-6 space-y-4 scroll-mt-2" data-testid="section-execution">
								<h3 class="text-sm font-semibold text-highlighted">
									{{ t('automations.configure.execution') }}
								</h3>
								<AutomationsStepFields v-if="execution && visible(execution.fields).length" :section="execution" />
								<div class="@container/settings">
									<div class="grid gap-x-6 gap-y-4 @paired/settings:grid-cols-2">
										<UFormField v-if="!trigger" :label="t('automations.onError.label')" :help="t(`automations.onError.${step.onError ?? 'fail'}Help`)" data-testid="setting-/onError">
											<USelect :model-value="step.onError ?? 'fail'" :items="onErrorItems" :disabled="readonly" class="w-full" data-testid="on-error" @update:model-value="setOnError($event as OnError)" />
										</UFormField>
										<UFormField :label="t('automations.inspector.stepId')" :help="t('automations.inspector.stepIdHelp', { id: step.id })">
											<p class="font-mono text-sm text-default py-1.5" data-testid="step-id">
												{{ step.id }}
											</p>
										</UFormField>
									</div>
								</div>
							</section>
						</div>
					</template>

					<template #outputs>
						<div class="px-6 py-6 space-y-4" data-testid="outputs-panel">
							<p class="text-sm text-muted max-w-prose">
								{{ t('automations.configure.outputsHelp') }}
							</p>
							<AutomationsStepOutputs :node="node" :step-id="step.id" :outputs="outputs" :test-step="testStep" :test-history="testHistory" detailed />
						</div>
					</template>

					<template #test>
						<div class="px-6 py-6 space-y-4" data-testid="test-panel">
							<p class="text-sm text-muted max-w-prose">
								{{ t('automations.configure.testHelp') }}
							</p>
							<AutomationsStepTest :node="node" :test-step="testStep" :test-history="testHistory" :readonly="readonly" @test="emit('test')" />
							<AutomationsControlConditionTest v-if="node?.id === 'avenvail.core.condition'" :step="step" :test-step="testStep" :test-history="testHistory" :choices="choices" :source-label="sourceLabel" />
							<AutomationsControlSwitchTest v-else-if="node?.id === 'avenvail.core.switch'" :step="step" :test-step="testStep" :test-history="testHistory" :choices="choices" :source-label="sourceLabel" />
						</div>
					</template>
				</UTabs>

				<footer class="shrink-0 flex items-center gap-4 px-6 py-3 border-t border-default max-sm:flex-wrap">
					<div class="flex-1 min-w-0">
						<AutomationsStepDisclosure v-if="external && node" :node="node" :settings="step.settings" :email="sendsEmail" />
					</div>
					<UButton
						v-if="errors.length || warnings.length"
						size="sm"
						color="neutral"
						variant="ghost"
						:icon="errors.length ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
						:class="errors.length ? 'text-error' : 'text-warning'"
						:label="errors.length ? t('automations.configure.problems', errors.length) : t('automations.configure.warnings', warnings.length)"
						data-testid="configure-problems"
						@click="showFirstProblem"
					/>
					<UButton :label="t('automations.configure.done')" data-testid="configure-done" @click="dialogOpen = false" />
				</footer>
			</div>
		</template>
	</UModal>
</template>

<script setup lang="ts">
import type { TabsItem } from '@nuxt/ui'

const open = defineModel<boolean>('open', { default: false })
const incomplete = new Map<symbol, () => void>()
provide(incompleteInputsKey, incomplete)
provide(stepEditorOpenKey, open)

const dialogOpen = computed({
	get: () => open.value,
	set: (value: boolean) => {
		const first = incomplete.values().next().value
		if (!value && first) {
			first()
			return
		}
		open.value = value
	},
})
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
	focus?: string | null
}>()
const emit = defineEmits<{
	change: []
	unsuggest: [path: string]
	touch: [path: string]
	test: []
}>()

type Tab = 'configuration' | 'advanced' | 'outputs' | 'test'

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const docs = useDocs()

const form = useStepForm(props, {
	change: () => emit('change'),
	unsuggest: path => emit('unsuggest', path),
	touch: path => emit('touch', path),
})
provide('workflow-step-form', form)
const { sections, visible, ruleKey, caseKey, matchSchema, properties, fieldIssues, sectionName, isAdvanced, sectionOf, stepIssues, external, setOnError } = form

const main = computed(() => sections.value.filter(s => !isAdvanced(s) && visible(s.fields).length))
const advanced = computed(() => sections.value.filter(s => isAdvanced(s) && s.kind !== 'advanced' && visible(s.fields).length))
const execution = computed(() => sections.value.find(s => s.kind === 'advanced'))

const onErrorItems = computed(() => (['fail', 'continue', 'route'] as OnError[])
	.filter(v => v !== 'continue' || props.singlePort)
	.map(v => ({ label: t(`automations.onError.${v}`), value: v })))

const errors = computed(() => props.issues.filter(i => i.severity === 'error'))
const warnings = computed(() => props.issues.filter(i => i.severity === 'warning'))

function tabOf(path: string | null | undefined): Tab {
	const id = sectionOf(path)
	if (!id || id === 'rules' || id === 'cases') return 'configuration'
	if (id === 'advanced') return 'advanced'
	const section = sections.value.find(s => s.id === id)
	return section && isAdvanced(section) ? 'advanced' : 'configuration'
}

const tabErrors = computed(() => {
	const counts: Record<Tab, number> = { configuration: 0, advanced: 0, outputs: 0, test: 0 }
	for (const issue of errors.value) {
		if (!issue.path || issue.path === '/type' || issue.path.startsWith('/edges')) continue
		counts[tabOf(issue.path)]++
	}
	return counts
})

const tabs = computed<TabsItem[]>(() => [
	{ label: t('automations.configure.tabs.configuration'), value: 'configuration', slot: 'configuration' as const },
	{ label: t('automations.configure.tabs.advanced'), value: 'advanced', slot: 'advanced' as const },
	{ label: t('automations.configure.tabs.outputs'), value: 'outputs', slot: 'outputs' as const },
	...(props.trigger ? [] : [{ label: t('automations.configure.tabs.test'), value: 'test', slot: 'test' as const }]),
])

const tab = ref<Tab>('configuration')
const body = ref<HTMLElement | null>(null)
const prefix = useId()

function anchor(id: string) {
	return `${prefix}-${id}`
}

function reveal(focus: string | null | undefined) {
	if (!focus) return
	const path = focus.startsWith('/') ? focus : null
	const section = path ? null : focus
	if (path) tab.value = tabOf(path)
	else if (section === 'outputs' || section === 'test') tab.value = section
	else {
		const found = sections.value.find(s => s.id === section)
		tab.value = section === 'advanced' || (found && isAdvanced(found)) ? 'advanced' : 'configuration'
	}
	setTimeout(() => {
		const root = body.value
		if (!root) return
		let target: HTMLElement | null = null
		if (path) {
			const parts = path.split('/')
			for (let n = parts.length; n > 1 && !target; n--) target = root.querySelector<HTMLElement>(`[data-testid="setting-${CSS.escape(parts.slice(0, n).join('/'))}"]`)
		}
		target ??= section ? document.getElementById(anchor(section)) : null
		if (!target) return
		target.scrollIntoView({ block: path ? 'center' : 'start' })
		target.querySelector<HTMLElement>('input, textarea, button[role="combobox"], [contenteditable="true"], button')?.focus({ preventScroll: true })
	}, 80)
}

watch(open, (now) => {
	if (now) {
		tab.value = 'configuration'
		nextTick(() => reveal(props.focus))
	}
}, { immediate: true })
watch(() => props.focus, (focus) => {
	if (open.value) reveal(focus)
})

function showFirstProblem() {
	const issue = errors.value[0] ?? warnings.value[0]
	if (issue?.path) reveal(issue.path)
}

const title = computed(() => catalogue.stepLabel(props.step, props.node))
const description = computed(() => catalogue.nodeDescription(props.node))
const details = computed(() => catalogue.nodeDetails(props.node))
const docsLink = computed(() => props.node && isFirstParty(props.node.pluginId) ? docs(`/reference/steps#${slug(catalogue.nodeName(props.node))}`) : undefined)

function slug(text: string) {
	return text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
}

function sectionHelp(section: InspectorSection) {
	return section.group && props.node ? catalogue.groupHelp(props.node, section.group) : ''
}
</script>
