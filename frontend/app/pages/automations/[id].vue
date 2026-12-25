<template>
	<UDashboardPanel id="workflow" :ui="{ body: tab === 'editor' ? 'p-0 sm:p-0 gap-0 sm:gap-0 flex-row overflow-hidden' : undefined }">
		<template #header>
			<UDashboardNavbar :ui="{ title: 'truncate' }">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #title>
					<UBreadcrumb :items="breadcrumb" class="min-w-0" :ui="{ item: 'min-w-0', link: 'min-w-0' }" data-testid="workflow-breadcrumb">
						<template #item-label="{ item, index }">
							<span class="truncate" :data-testid="index === 1 ? 'workflow-title' : undefined">{{ item.label }}</span>
						</template>
					</UBreadcrumb>
					<span v-if="workflow" class="flex items-center gap-1.5 text-meta text-muted font-normal shrink-0">
						<span data-testid="draft-status">{{ workflow.publishedRevision === null ? t('automations.status.notPublished') : workflow.draftChanged ? t('automations.status.unpublishedChanges') : t('automations.status.published', { n: workflow.publishedRevision }) }}</span>
						<template v-if="tab === 'editor'">
							<span aria-hidden="true" class="hidden sm:inline">·</span>
							<span class="hidden sm:inline" :class="{ 'text-error': saveState === 'failed' }" aria-live="polite" data-testid="save-state">{{ t(`automations.save.${saveState}`) }}</span>
						</template>
					</span>
				</template>
				<template v-if="workflow" #right>
					<UTooltip :text="workflow.publishedRevision === null ? t('automations.active.needsPublish') : t('automations.active.help', { n: workflow.publishedRevision })">
						<USwitch
							:model-value="workflow.enabled"
							:disabled="workflow.publishedRevision === null || toggling"
							:label="t('automations.active.label')"
							size="sm"
							class="pe-2 me-1 border-e border-default"
							data-testid="workflow-enabled"
							@update:model-value="setEnabled"
						/>
					</UTooltip>
					<UButton icon="i-lucide-flask-conical" color="neutral" variant="outline" data-testid="workflow-test" @click="openTest">
						{{ t('automations.test.action') }}
					</UButton>
					<UButton
						icon="i-lucide-upload"
						:loading="publishing"
						:disabled="!workflow.draftChanged && workflow.publishedRevision !== null"
						data-testid="workflow-publish"
						@click="publish()"
					>
						{{ t('automations.publish') }}
					</UButton>
					<AppIconButton :to="docs('/automations/editor')" target="_blank" icon="i-lucide-book-open" :label="t('docs.editor')" data-testid="workflow-docs" />
					<UDropdownMenu :items="menu" :content="{ align: 'end' }">
						<AppIconButton icon="i-lucide-ellipsis" :label="t('automations.more')" data-testid="workflow-more" />
					</UDropdownMenu>
				</template>
			</UDashboardNavbar>
			<UDashboardToolbar v-if="workflow">
				<template #left>
					<UTabs v-model="tab" :items="tabs" :content="false" variant="link" size="sm" class="-mb-px" />
				</template>
				<template #right>
					<template v-if="tab === 'editor'">
						<UFieldGroup size="sm">
							<AppIconButton :kbds="['meta', 'z']" icon="i-lucide-undo-2" variant="outline" :disabled="!canUndo" :label="t('automations.undo')" data-testid="undo" @click="undo" />
							<AppIconButton :kbds="['meta', 'shift', 'z']" icon="i-lucide-redo-2" variant="outline" :disabled="!canRedo" :label="t('automations.redo')" data-testid="redo" @click="redo" />
						</UFieldGroup>
						<UFieldGroup size="sm">
							<UButton :color="view === 'canvas' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-workflow" :aria-pressed="view === 'canvas'" :aria-label="t('automations.view.canvas')" data-testid="view-canvas" @click="view = 'canvas'">
								<span class="hidden sm:inline">{{ t('automations.view.canvas') }}</span>
							</UButton>
							<UButton :color="view === 'outline' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-list-tree" :aria-pressed="view === 'outline'" :aria-label="t('automations.view.outline')" data-testid="view-outline" @click="view = 'outline'">
								<span class="hidden sm:inline">{{ t('automations.view.outline') }}</span>
							</UButton>
						</UFieldGroup>
						<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" data-testid="add-step" @click="openAdd()">
							{{ t('automations.addStep') }}
						</UButton>
						<UFieldGroup size="sm" class="max-md:hidden">
							<AppIconButton
								:icon="panelOpen ? 'i-lucide-panel-right-close' : 'i-lucide-panel-right-open'"
								:label="panelOpen ? t('automations.inspector.collapse') : t('automations.inspector.expand')"
								:aria-pressed="panelOpen"
								data-testid="inspector-toggle"
								@click="setPanelOpen(!panelOpen)"
							/>
							<AppIconButton
								:icon="panelPinned ? 'i-lucide-pin-off' : 'i-lucide-pin'"
								:color="panelPinned ? 'primary' : 'neutral'"
								:label="panelPinned ? t('automations.inspector.unpin') : t('automations.inspector.pin')"
								:aria-pressed="panelPinned"
								data-testid="inspector-pin"
								@click="setPanelPinned(!panelPinned)"
							/>
						</UFieldGroup>
					</template>
				</template>
			</UDashboardToolbar>
			<AutomationsWorkflowMail v-if="workflow" :workflow="workflow" :state="mail" />
		</template>

		<template #body>
			<UAlert v-if="loadError" color="error" variant="subtle" :title="t('automations.loadOneError')" :description="problemMessage(loadError)" class="m-4">
				<template #actions>
					<UButton size="xs" color="neutral" variant="outline" @click="load">
						{{ t('common.retry') }}
					</UButton>
				</template>
			</UAlert>

			<template v-else-if="workflow && definition && tab === 'editor'">
				<div class="flex-1 min-w-0 flex flex-col">
					<div v-if="legacyDates" class="flex flex-wrap items-center gap-x-2 border-b border-default bg-elevated/50 px-4 py-2 text-sm text-muted" data-testid="date-rules-note">
						{{ t(definition.schemaVersion === 1 ? 'automations.dateRules.before' : 'automations.dateRules.after') }}
						<AppDocsLink path="/automations/editor#date-rules" />
					</div>
					<div class="flex-1 min-h-0 relative" :class="{ 'overflow-y-auto p-4': view === 'outline' }">
						<div
							v-if="testRun"
							class="flex flex-wrap items-center gap-2 bg-default border border-default rounded-md px-3 py-1.5 shadow-xs text-sm"
							:class="view === 'canvas' ? 'absolute top-3 start-3 z-10 max-w-[calc(100%-1.5rem)]' : 'mb-3'"
							role="status"
							data-testid="test-status"
						>
							<UIcon :name="runStatus[testRun.run.state].icon" class="size-4 shrink-0" :class="statusText[runStatus[testRun.run.state].color]" />
							<span class="min-w-0 truncate">{{ t(testRun.run.subjectFileName ? 'automations.test.status' : 'automations.test.statusNoFile', { state: t(`automations.runStates.${testRun.run.state}`), file: testRun.run.subjectFileName ?? '' }) }}</span>
							<UButton :to="`/automations/runs/${testRun.run.id}`" size="xs" color="neutral" variant="link" class="px-0">
								{{ t('automations.test.details') }}
							</UButton>
							<AppIconButton icon="i-lucide-x" size="xs" :label="t('automations.test.clear')" @click="clearTest" />
						</div>
						<AutomationsWorkflowCanvas
							v-if="view === 'canvas'"
							ref="canvas"
							v-model:selected="selected"
							v-model:selected-edge="selectedEdge"
							:definition="definition"
							:ports-of="portsOf"
							:positions="layout.positions"
							:issues="issues"
							:states="testStates"
							:viewport-key="workflow.id"
							:strict="attempted"
							@connect="connect"
							@add="(from, port, at, anchor) => from ? openPicker(from, port, at, anchor) : openAdd(at)"
							@insert="openInsert"
							@move="moveStep"
							@arrange="arrange"
							@remove="removeStep"
							@duplicate="duplicateStep"
							@disconnect="disconnect"
							@change-trigger="changeTrigger"
							@configure="configure"
						/>
						<AutomationsWorkflowOutline
							v-else
							v-model:selected="selected"
							:definition="definition"
							:ports-of="portsOf"
							:issues="issues"
							:states="testStates"
							:strict="attempted"
							@connect="connect"
							@disconnect="disconnect"
							@add="openPicker"
						/>
						<div v-if="view === 'canvas' && selectedEdge !== null" class="absolute top-3 start-1/2 -translate-x-1/2 flex items-center gap-2 bg-default border border-default rounded-md px-3 py-1.5 shadow-xs text-sm">
							<span class="text-muted">{{ t('automations.edgeSelected') }}</span>
							<UButton icon="i-lucide-unlink" size="xs" color="error" variant="ghost" data-testid="edge-delete" @click="disconnect(selectedEdge)">
								{{ t('automations.removeConnection') }}
							</UButton>
						</div>
					</div>
					<AutomationsProblemsPanel v-model:open="problemsOpen" :issues="issues" :strict="attempted" :source-label="sourceLabel" @select="goToIssue" />
				</div>

				<aside
					v-show="panelOpen"
					class="relative shrink-0 border-s border-default bg-default flex flex-col min-h-0 max-md:absolute max-md:inset-y-0 max-md:end-0 max-md:z-10 max-md:shadow-lg max-md:!w-full max-md:max-w-sm"
					:class="{ 'max-md:hidden': !selectedStep }"
					:style="{ width: `${panelWidth}px` }"
					:aria-label="t('automations.panel')"
					data-testid="inspector"
				>
					<div
						class="absolute inset-y-0 start-0 z-20 w-1.5 -ms-0.5 cursor-ew-resize hover:bg-primary/30 max-md:hidden touch-none"
						role="separator"
						aria-orientation="vertical"
						:aria-label="t('automations.inspector.resize')"
						:aria-valuenow="panelWidth"
						:aria-valuemin="panelLimits.min"
						:aria-valuemax="panelLimits.max"
						tabindex="0"
						@pointerdown="startResize"
						@keydown.left.prevent="setPanelWidth(panelWidth + 16)"
						@keydown.right.prevent="setPanelWidth(panelWidth - 16)"
					/>
					<AutomationsStepSettings
						v-if="selectedStep && stepBindings"
						:key="`${selectedStep.id}${selectedStep.type}${editKey}`"
						v-bind="stepBindings"
						:schedule-zone="scheduleZone"
						v-on="stepEvents"
						@close="selected = null"
					>
						<template v-if="workflow" #trigger>
							<AutomationsTriggerPanel
								:node-id="stepBindings.node?.id"
								:workflow="workflow"
								:override="scheduleZone.value"
								:workflow-zone="workflowZone"
								:published-zone="draft.publishedScheduleZone.value ?? inheritedZone.id"
								:mail="mail"
								@preview="openPreview"
							/>
						</template>
					</AutomationsStepSettings>
					<div v-else class="p-4 space-y-4 overflow-y-auto" data-testid="inspector-empty">
						<p class="text-sm text-muted">
							{{ t('automations.selectHelp') }}
						</p>
						<UAlert v-if="isManual" color="neutral" variant="subtle" icon="i-lucide-info" :description="t('automations.manualHelp')" />
					</div>
				</aside>
			</template>

			<AutomationsWorkflowRuns v-else-if="workflow && tab === 'runs'" v-model:filter="runFilter" :workflow-id="workflow.id" />

			<AutomationsWorkflowSettings
				v-else-if="workflow && definition && tab === 'settings'"
				:workflow="workflow"
				:definition="definition"
				:zone="draft.workflowZone.value"
				:inherited-zone="inheritedZone"
				:issues="issues"
				:toggling="toggling"
				:allowing="allowing"
				@rename="renameWorkflow"
				@set-enabled="setEnabled"
				@set-allow-assistants="setAllowAssistants"
				@set-options="setOptions"
				@set-zone="draft.setZone('workflow', $event)"
				@change="changed(true)"
			/>

			<AutomationsStepEditor
				v-if="selectedStep && stepBindings && !stepBindings.trigger"
				:key="`${selectedStep.id}${selectedStep.type}${editKey}`"
				v-model:open="configureOpen"
				v-bind="stepBindings"
				:focus="configureFocus"
				@change="stepEvents.change"
				@unsuggest="stepEvents.unsuggest"
				@touch="stepEvents.touch"
				@test="stepEvents.test"
			/>

			<AutomationsTestDialog v-model:open="testOpen" :needs-tag="needsTag" :needs-file="needsFile" :sample-body="sampleBody" :sample-email="sampleEmail" :mailbox-email="testEmail" :minimal-history="minimalHistory" :busy="testing" :external="testExternal" @start="startTest" @browse="browseMailbox" />

			<AutomationsMailPreview v-model:open="previewOpen" :workflow-id="id" @test="testWithEmail" />
			<AutomationsMailEmails :state="mail" :held="!workflow?.enabled" />

			<AutomationsNodePicker
				v-if="definition"
				v-model:open="pickerOpen"
				:kind="picker?.kind ?? 'step'"
				:workflow-kind="definition.kind"
				:anchor="picker?.anchor"
				:source-outputs="picker?.from ? outputsOf(picker.from) : []"
				:source-node="picker?.from ? nodeOf(picker.from) : undefined"
				:source-port="picker?.port"
				@pick="pick"
			/>

			<AppConfirmDialog
				v-model:open="confirmDatesOpen"
				:title="t('automations.dateRules.title')"
				:description="t('automations.dateRules.description')"
				:confirm-label="t('automations.publish')"
				:busy="publishing"
				color="primary"
				confirm-testid="publish-dates-confirm"
				@confirm="publish(true)"
			/>

			<AppConfirmDialog
				v-model:open="discardOpen"
				:title="t('automations.discardTitle')"
				:description="t('automations.discardHelp')"
				:confirm-label="t('automations.discard')"
				confirm-testid="discard-confirm"
				@confirm="discard"
			/>

			<AppConfirmDialog
				v-model:open="deleteOpen"
				:title="t('automations.deleteTitle', { name: workflow?.name })"
				:description="t('automations.deleteHelp')"
				:confirm-label="t('common.delete')"
				confirm-testid="delete-confirm"
				@confirm="deleteWorkflow"
			/>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { DropdownMenuItem, TabsItem } from '@nuxt/ui'
import type { PreviewedEmailItem } from '~/api/generated'

const route = useRoute()
const docs = useDocs()
const { accountZone, accountSource } = useTimeZones()
const { t } = useI18n()
const catalogue = useWorkflowNodes()
const id = computed(() => String(route.params.id))
const canvas = ref<{ fit: () => void, reveal: (id: string) => void, center: (id: string) => void } | null>(null)
const selected = ref<string | null>(null)
const selectedEdge = ref<number | null>(null)

const draft = useWorkflowDraft({
	id: () => id.value,
	loadNodes: catalogue.load,
	onRestored: () => {
		if (selected.value && !graph.value.step(selected.value)) selected.value = null
		selectedEdge.value = null
	},
})
const { workflow, definition, legacyDates, layout, shapes, loadError, editKey, saveState, canUndo, canRedo, load, changed, moved, flush } = draft
const inheritedZone = computed(() => draft.inheritedZone.value ?? { id: accountZone.value, source: accountSource.value })
const workflowZone = computed(() => draft.workflowZone.value ?? inheritedZone.value.id)
provide(workflowZoneKey, workflowZone)
const scheduleZone = computed(() => ({
	value: draft.scheduleZone.value,
	set: (zone: string | null) => draft.setZone('schedule', zone),
}))
const { graph, nodeOf, portsOf, outputsOf, sourceIcon, sourceLabel } = useWorkflowGraph({ definition, shapes, catalogue })
const { issues, attempted, problemsOpen, touch, shown, blocked, fromProblem } = useWorkflowIssues({
	waitZone: () => definition.value?.schemaVersion === 2 ? workflowZone.value : null,
	serverIssues: draft.serverIssues,
	applyIssues: draft.applyIssues,
	steps: () => (definition.value?.steps ?? []).map(step => ({ id: step.id, node: catalogue.find(step.type), settings: step.settings })),
})

await load()

type EditorTab = 'editor' | 'runs' | 'settings'
const tab = computed<EditorTab>({
	get: () => route.query.tab === 'runs' || route.query.tab === 'settings' ? route.query.tab : 'editor',
	set: value => navigateTo({ query: { ...route.query, tab: value === 'editor' ? undefined : value, runs: value === 'runs' ? route.query.runs : undefined } }, { replace: true }),
})
const tabs = computed<TabsItem[]>(() => [
	{ label: t('automations.tabs.editor'), value: 'editor', icon: 'i-lucide-workflow' },
	{ label: t('automations.tabs.runs'), value: 'runs', icon: 'i-lucide-history' },
	{ label: t('automations.tabs.settings'), value: 'settings', icon: 'i-lucide-settings-2' },
])
const runFilter = computed({
	get: () => typeof route.query.runs === 'string' ? route.query.runs : 'all',
	set: (value: string) => navigateTo({ query: { ...route.query, runs: value === 'all' ? undefined : value } }, { replace: true }),
})
const breadcrumb = computed(() => [
	{ label: t('nav.workflows'), to: '/automations' },
	{ label: workflow.value?.name ?? '', ui: { link: 'text-highlighted' } },
])

const selectedStep = computed(() => selected.value ? graph.value.step(selected.value) : undefined)
const { fields: userFields, refresh: refreshFields } = useFields()
onMounted(() => { refreshFields().catch(() => {}) })
const selectedChoices = computed(() => selected.value ? valuesFor(graph.value, selected.value, outputsOf, userFields.value) : [])
const selectedIssues = computed(() => issues.value.filter(i => i.stepId === selected.value && shown(i)))

async function openTest() {
	await flush()
	if (saveState.value === 'saved' && !blocked()) testOpen.value = true
}

function undo() {
	if (tab.value === 'editor') draft.undo()
}

function redo() {
	if (tab.value === 'editor') draft.redo()
}

const editing = useWorkflowEditing({
	definition,
	layout,
	graph,
	portsOf,
	outputsOf,
	findNode: catalogue.find,
	fields: () => userFields.value,
	selected,
	selectedEdge,
	changed: () => changed(),
	moved,
	reveal: stepId => nextTick(() => canvas.value?.reveal(stepId)),
	focusStep: stepId => editorView.focusStep(stepId),
})
const { picker, pickerOpen, openPicker, openInsert, openAdd, changeTrigger, pick, moveStep, arrange, connect, disconnect, removeStep, duplicateStep, rename, unsuggest } = editing

defineShortcuts({
	delete: () => removeSelection(),
	backspace: () => removeSelection(),
	meta_z: () => undo(),
	meta_shift_z: () => redo(),
	meta_y: () => redo(),
})

function removeSelection() {
	if (tab.value === 'editor') editing.removeSelection()
}

const mail = useWorkflowMail(() => workflow.value)
const previewOpen = ref(false)
const testEmail = ref<PreviewedEmailItem | null>(null)
watch(id, () => {
	previewOpen.value = false
	testEmail.value = null
})
watch(() => {
	const { connection, folder } = (definition.value?.trigger.settings ?? {}) as { connection?: { id?: string }, folder?: string }
	return `${connection?.id}:${folder}`
}, () => { testEmail.value = null })

async function openPreview() {
	await flush()
	if (saveState.value === 'saved') previewOpen.value = true
}

function browseMailbox() {
	testOpen.value = false
	openPreview()
}

function testWithEmail(email: PreviewedEmailItem) {
	testEmail.value = email
	previewOpen.value = false
	openTest()
}

const testOpen = ref(false)
const configureOpen = ref(false)
const configureFocus = ref<string | null>(null)
let returnToConfigure = false
watch(testOpen, (open) => {
	if (open || !returnToConfigure) return
	returnToConfigure = false
	configureOpen.value = true
})
watch(selected, () => { configureOpen.value = false })

function configure(stepId: string, focus?: string) {
	const node = nodeOf(stepId)
	if (stepId === triggerId || !node || (node.surface ?? 'inline') === 'inline') return false
	selected.value = stepId
	nextTick(() => {
		configureFocus.value = focus ?? null
		configureOpen.value = true
	})
	return true
}

function usages(stepId: string, output: string, value: string) {
	const ref = `steps.${stepId}.${output}`
	const literal = JSON.stringify(value)
	return (definition.value?.steps ?? [])
		.filter(s => s.id !== stepId)
		.filter((s) => {
			const text = JSON.stringify(s.settings ?? {})
			return text.includes(ref) && text.includes(literal)
		})
		.map(s => catalogue.stepLabel(s))
}

function setOptions(options: Record<string, unknown> | undefined) {
	if (!definition.value) return
	if (options) definition.value.options = options
	else delete definition.value.options
}

const stepBindings = computed(() => {
	const step = selectedStep.value
	if (!step || !definition.value) return null
	return {
		step: selected.value === triggerId ? definition.value.trigger as StepDefinition : step,
		node: nodeOf(step.id),
		trigger: step.id === triggerId,
		choices: selectedChoices.value,
		issues: selectedIssues.value,
		suggested: editing.suggestedFor(step.id),
		readonly: false,
		singlePort: (shapes.value.get(step.id)?.ports ?? nodeOf(step.id)?.ports ?? []).filter(p => p !== 'error').join() === 'next',
		workflowKind: definition.value.kind,
		timeZone: workflowZone.value,
		strict: attempted.value,
		outputs: outputsOf(step.id),
		testStep: testStep.value,
		testHistory: testHistory.value,
		sourceLabel,
		sourceIcon,
		sendsEmail: !readsEmail(definition.value, step.id, nodeOf) ? undefined : startsFromEmail(definition.value) ? 'run' as const : 'file' as const,
		usages: (output: string, value: string) => usages(step.id, output, value),
		renameBranch: (from: string, to: string, stillUsed: boolean) => {
			if (definition.value) definition.value.edges = renameBranchEdges(definition.value.edges, step.id, from, to, stillUsed)
		},
	}
})

const stepEvents = computed(() => {
	const id = selectedStep.value?.id ?? ''
	return {
		change: () => changed(true),
		unsuggest: (path: string) => unsuggest(id, path),
		touch: (path: string) => touch(id, path),
		rename: (name: string) => rename(id, name),
		changeTrigger,
		duplicate: () => duplicateStep(id),
		remove: () => removeStep(id),
		configure: (focus?: string) => {
			configureFocus.value = focus ?? null
			configureOpen.value = true
		},
		test: async () => {
			await flush()
			if (saveState.value !== 'saved' || blocked()) return
			returnToConfigure = configureOpen.value
			configureOpen.value = false
			testOpen.value = true
		},
	}
})
const { testing, testRun, needsTag, needsFile, sampleBody, sampleEmail, minimalHistory, testStates, testStep, testHistory, testExternal, start: startTest, clear: clearTest } = useWorkflowTest({
	id: () => id.value,
	definition,
	findNode: catalogue.find,
	selected,
	flush,
	fromProblem,
	onStarted: () => { testOpen.value = false },
})

const { publishing, publish, confirmDatesOpen, toggling, setEnabled, allowing, setAllowAssistants, rename: renameWorkflow, discardOpen, discard, deleteOpen, remove: deleteWorkflow, downloadTemplate } = useWorkflowLifecycle({
	id: () => id.value,
	workflow,
	flush,
	settle: draft.settle,
	reload: draft.reload,
	blocked: () => saveState.value !== 'saved' || blocked(),
	needsDateConfirmation: () => legacyDates.value && definition.value?.schemaVersion === 2,
	onPublished: draft.onPublished,
	fromProblem,
	onDiscarded: () => {
		selected.value = null
		editing.clearSuggestions()
	},
})

const menu = computed<DropdownMenuItem[][]>(() => [[
	{ label: t('automations.settings.title'), icon: 'i-lucide-settings-2', onSelect: () => { tab.value = 'settings' } },
	{ label: t('automations.discard'), icon: 'i-lucide-undo-2', disabled: !workflow.value?.draftChanged || workflow.value?.publishedRevision === null, onSelect: () => { discardOpen.value = true } },
	{ label: t('automations.templates.download'), icon: 'i-lucide-file-down', onSelect: downloadTemplate },
], [
	{ label: t('automations.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => { deleteOpen.value = true } },
]])

const editorView = useWorkflowEditorView({
	id: () => id.value,
	selected,
	exists: stepId => stepId === triggerId || !!graph.value.step(stepId),
	reveal: stepId => canvas.value?.reveal(stepId),
})
const { view, panelLimits, panelWidth, panelPinned, panelOpen, setPanelWidth, setPanelOpen, setPanelPinned, startResize } = editorView

const isManual = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'avenvail.core.manual')

function goToIssue(issue: ValidationIssue) {
	if (!issue.stepId) {
		if (issue.path?.startsWith('/options')) tab.value = 'settings'
		return
	}
	const stepId = issue.stepId
	selectedEdge.value = null
	selected.value = stepId
	setPanelOpen(true)
	if (issue.path) touch(stepId, issue.path)
	canvas.value?.center(stepId)
	if (issue.path && issue.path !== '/type' && !issue.path.startsWith('/edges') && nodeOf(stepId)?.surface === 'expanded' && configure(stepId, issue.path)) return
	nextTick(() => {
		const field = issue.path && document.querySelector<HTMLElement>(`[data-testid="setting-${CSS.escape(issue.path)}"]`)
		if (!field) return
		field.scrollIntoView({ block: 'center' })
		field.querySelector<HTMLElement>('input, textarea, button[role="combobox"], [tabindex="0"], button')?.focus({ preventScroll: true })
	})
}
</script>
