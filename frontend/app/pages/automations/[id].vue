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
						@click="publish"
					>
						{{ t('automations.publish') }}
					</UButton>
					<UTooltip :text="t('docs.editor')">
						<UButton :to="docs('/automations/editor')" target="_blank" icon="i-lucide-book-open" color="neutral" variant="ghost" :aria-label="t('docs.editor')" data-testid="workflow-docs" />
					</UTooltip>
					<UDropdownMenu :items="menu" :content="{ align: 'end' }">
						<UButton icon="i-lucide-ellipsis" color="neutral" variant="ghost" :aria-label="t('automations.more')" data-testid="workflow-more" />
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
							<UTooltip :text="t('automations.undo')" :kbds="['meta', 'z']">
								<UButton icon="i-lucide-undo-2" color="neutral" variant="outline" :disabled="!canUndo" :aria-label="t('automations.undo')" data-testid="undo" @click="undo" />
							</UTooltip>
							<UTooltip :text="t('automations.redo')" :kbds="['meta', 'shift', 'z']">
								<UButton icon="i-lucide-redo-2" color="neutral" variant="outline" :disabled="!canRedo" :aria-label="t('automations.redo')" data-testid="redo" @click="redo" />
							</UTooltip>
						</UFieldGroup>
						<UFieldGroup size="sm">
							<UButton :color="view === 'canvas' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-workflow" :aria-pressed="view === 'canvas'" data-testid="view-canvas" @click="view = 'canvas'">
								<span class="hidden sm:inline">{{ t('automations.view.canvas') }}</span>
							</UButton>
							<UButton :color="view === 'outline' ? 'primary' : 'neutral'" variant="outline" icon="i-lucide-list-tree" :aria-pressed="view === 'outline'" data-testid="view-outline" @click="view = 'outline'">
								<span class="hidden sm:inline">{{ t('automations.view.outline') }}</span>
							</UButton>
						</UFieldGroup>
						<UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" data-testid="add-step" @click="openAdd()">
							{{ t('automations.addStep') }}
						</UButton>
						<UFieldGroup size="sm" class="max-md:hidden">
							<UTooltip :text="panelOpen ? t('automations.inspector.collapse') : t('automations.inspector.expand')">
								<UButton
									:icon="panelOpen ? 'i-lucide-panel-right-close' : 'i-lucide-panel-right-open'"
									color="neutral"
									variant="ghost"
									:aria-label="panelOpen ? t('automations.inspector.collapse') : t('automations.inspector.expand')"
									:aria-pressed="panelOpen"
									data-testid="inspector-toggle"
									@click="setPanelOpen(!panelOpen)"
								/>
							</UTooltip>
							<UTooltip :text="panelPinned ? t('automations.inspector.unpin') : t('automations.inspector.pin')">
								<UButton
									:icon="panelPinned ? 'i-lucide-pin-off' : 'i-lucide-pin'"
									:color="panelPinned ? 'primary' : 'neutral'"
									variant="ghost"
									:aria-label="panelPinned ? t('automations.inspector.unpin') : t('automations.inspector.pin')"
									:aria-pressed="panelPinned"
									data-testid="inspector-pin"
									@click="setPanelPinned(!panelPinned)"
								/>
							</UTooltip>
						</UFieldGroup>
					</template>
				</template>
			</UDashboardToolbar>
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
					<div class="flex-1 min-h-0 relative" :class="{ 'overflow-y-auto p-4': view === 'outline' }">
						<div
							v-if="testRun"
							class="flex flex-wrap items-center gap-2 bg-default border border-default rounded-md px-3 py-1.5 shadow-xs text-sm"
							:class="view === 'canvas' ? 'absolute top-3 start-3 z-10 max-w-[calc(100%-1.5rem)]' : 'mb-3'"
							role="status"
							data-testid="test-status"
						>
							<UIcon :name="runStatus[testRun.run.state].icon" class="size-4 shrink-0" :class="statusText[runStatus[testRun.run.state].color]" />
							<span class="min-w-0 truncate">{{ t('automations.test.status', { state: t(`automations.runStates.${testRun.run.state}`), file: testRun.run.subjectFileName ?? '' }) }}</span>
							<UButton :to="`/automations/runs/${testRun.run.id}`" size="xs" color="neutral" variant="link" class="px-0">
								{{ t('automations.test.details') }}
							</UButton>
							<UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.test.clear')" @click="clearTest" />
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
						v-on="stepEvents"
						@close="selected = null"
					/>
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
				:issues="issues"
				:toggling="toggling"
				@rename="renameWorkflow"
				@set-enabled="setEnabled"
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

			<AutomationsTestDialog v-model:open="testOpen" :needs-tag="needsTag" :busy="testing" :external="testExternal" @start="startTest" />

			<AutomationsNodePicker
				v-if="definition"
				v-model:open="pickerOpen"
				:kind="picker?.kind ?? 'step'"
				:workflow-kind="definition.kind"
				:anchor="picker?.anchor"
				:source-outputs="picker?.from ? outputsOf(picker.from) : []"
				@pick="pick"
			/>

			<UModal v-model:open="discardOpen" :title="t('automations.discardTitle')" :description="t('automations.discardHelp')">
				<template #footer>
					<div class="flex justify-end gap-2 w-full">
						<UButton color="neutral" variant="ghost" @click="discardOpen = false">
							{{ t('common.cancel') }}
						</UButton>
						<UButton color="error" data-testid="discard-confirm" @click="discard">
							{{ t('automations.discard') }}
						</UButton>
					</div>
				</template>
			</UModal>

			<UModal v-model:open="deleteOpen" :title="t('automations.deleteTitle', { name: workflow?.name })" :description="t('automations.deleteHelp')">
				<template #footer>
					<div class="flex justify-end gap-2 w-full">
						<UButton color="neutral" variant="ghost" @click="deleteOpen = false">
							{{ t('common.cancel') }}
						</UButton>
						<UButton color="error" data-testid="delete-confirm" @click="deleteWorkflow">
							{{ t('common.delete') }}
						</UButton>
					</div>
				</template>
			</UModal>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { DropdownMenuItem, TabsItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

const route = useRoute()
const docs = useDocs()
const { t } = useI18n()
const toast = useToast()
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
const { workflow, definition, layout, shapes, loadError, editKey, saveState, canUndo, canRedo, load, changed, moved, flush } = draft
const { graph, nodeOf, portsOf, outputsOf, sourceIcon, sourceLabel } = useWorkflowGraph({ definition, shapes, catalogue })
const { issues, attempted, problemsOpen, touch, shown, blocked, fromProblem } = useWorkflowIssues({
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
	if (!blocked()) testOpen.value = true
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
		strict: attempted.value,
		outputs: outputsOf(step.id),
		testStep: testStep.value,
		testHistory: testHistory.value,
		sourceLabel,
		sourceIcon,
		usages: (output: string, value: string) => usages(step.id, output, value),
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
		test: () => {
			if (blocked()) return
			returnToConfigure = configureOpen.value
			configureOpen.value = false
			testOpen.value = true
		},
	}
})
const testing = ref(false)
const testRun = ref<RunDetail | null>(null)
const needsTag = computed(() => catalogue.find(definition.value?.trigger.type)?.id === 'avenvail.core.tag-added')
const testStates = computed(() => testRun.value ? Object.fromEntries(testRun.value.steps.map(s => [s.stepId, s])) : undefined)
const testStep = computed(() => testRun.value && selected.value ? testRun.value.steps.find(s => s.stepId === selected.value) : undefined)
const testHistory = computed(() => testRun.value && selected.value ? testRun.value.history.filter(h => h.stepId === selected.value) : [])

const testExternal = computed(() => {
	const nodes = (definition.value?.steps ?? []).map(s => catalogue.find(s.type))
	return { processing: nodes.some(n => n?.externalProcessing), mutations: nodes.some(n => n?.externalMutation) }
})

async function startTest(fileId: string, tagId: string | null, switches: { externalProcessing: boolean, externalMutations: boolean }) {
	testing.value = true
	try {
		await flush()
		const { runId } = (await Api.testWorkflow({ path: { id: id.value }, body: { fileId, tagId, ...switches } })).data
		testOpen.value = false
		await pollTest(runId)
	}
	catch (e) {
		fromProblem(e)
		toast.add({ title: t('automations.test.error'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
	finally {
		testing.value = false
	}
}

let testRunId: string | null = null
async function pollTest(runId: string) {
	testRunId = runId
	try {
		const fresh = (await Api.getWorkflowRun({ path: { id: runId } })).data as RunDetail
		if (testRunId === runId) testRun.value = fresh
	}
	catch (e) {
		toast.add({ title: t('automations.run.loadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}

const testOpenRun = computed(() => !!testRun.value && openRunStates.includes(testRun.value.run.state))
useLiveRefresh(async () => { if (testRunId) await pollTest(testRunId) }, {
	events: ['runs.changed'],
	active: () => !!testRunId,
	matches: change => !!testRunId && (change.runIds?.includes(testRunId) ?? false),
	fallback: 2000,
	polling: () => testOpenRun.value,
})

function clearTest() {
	testRunId = null
	testRun.value = null
}

onBeforeUnmount(clearTest)

const publishing = ref(false)
async function publish() {
	publishing.value = true
	try {
		await flush()
		if (blocked()) return
		workflow.value = (await Api.publishWorkflow({ path: { id: id.value } })).data
		toast.add({ title: t('automations.published'), description: workflow.value.enabled ? undefined : t('automations.publishedHelp'), color: 'success', icon: 'i-lucide-check' })
	}
	catch (e) {
		fromProblem(e)
		toast.add({ title: t('automations.publishError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
	finally {
		publishing.value = false
	}
}

const discardOpen = ref(false)
async function discard() {
	try {
		await draft.settle()
		await Api.discardWorkflowDraft({ path: { id: id.value } })
		discardOpen.value = false
		selected.value = null
		editing.clearSuggestions()
		await draft.reload()
	}
	catch (e) {
		toast.add({ title: t('automations.discardError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}

const toggling = ref(false)
async function setEnabled(enabled: boolean) {
	toggling.value = true
	try {
		workflow.value = (enabled
			? await Api.enableWorkflow({ path: { id: id.value } })
			: await Api.disableWorkflow({ path: { id: id.value }, body: { cancelRuns: false } })).data
	}
	catch (e) {
		toast.add({ title: t(enabled ? 'automations.enableError' : 'automations.disableError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
	finally {
		toggling.value = false
	}
}

async function renameWorkflow(name: string) {
	try {
		workflow.value = (await Api.renameWorkflow({ path: { id: id.value }, body: { name } })).data
	}
	catch (e) {
		toast.add({ title: t('automations.renameError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}

const deleteOpen = ref(false)
async function deleteWorkflow() {
	try {
		draft.cancelSave()
		await Api.deleteWorkflow({ path: { id: id.value } })
		deleteOpen.value = false
		await navigateTo('/automations')
	}
	catch (e) {
		toast.add({ title: t('automations.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}

async function downloadTemplate() {
	try {
		await flush()
		const { data: template } = await Api.exportWorkflow({ path: { id: id.value } })
		const slug = (workflow.value?.name ?? 'workflow').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'workflow'
		downloadJson(template, `${slug}.avenvail-template.json`)
	}
	catch (e) {
		toast.add({ title: t('automations.templates.downloadError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}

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
