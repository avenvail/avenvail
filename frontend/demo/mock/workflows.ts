import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { Definition } from './engine'
import type { DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import { waitInputTime } from '~/utils/dates'
import { upgradeWorkflowDefinition } from '~/utils/workflowUpgrade'
import { definitionZones, isTerminal, mayStart, nodeOf, startRun, startRunAsync, triggerAccepts } from './engine'
import { notFound, on, Problem, query, unavailable } from './http'
import { checkTimes, emailValues, noChecks, previewEmails } from './mailbox'
import { chosenResources, libraryTemplates, templateCatalog } from './templates'
import type { LibraryTemplate } from './templates'
import { requireFile } from './views'
import { supportedTimeZone } from './workflowDates'

function emptyDefinition(kind: string): Definition {
	return { schemaVersion: 2, kind, trigger: { type: 'avenvail.core.manual@1', settings: {} }, steps: [], edges: [] }
}

/** Object property order doesn't count as an edit. Array order does. */
function canonicalJson(value: unknown) {
	return JSON.stringify(value, (_, v) => v && typeof v === 'object' && !Array.isArray(v)
		? Object.fromEntries(Object.keys(v).sort().map(key => [key, v[key]]))
		: v)
}

export function parseDefinition(json: unknown): Definition {
	const d = (json ?? {}) as Partial<Definition>
	return {
		schemaVersion: d.schemaVersion ?? 1,
		kind: d.kind ?? 'library',
		trigger: { settings: {}, ...(d.trigger ?? { type: 'avenvail.core.manual@1' }) },
		steps: (d.steps ?? []).map(s => ({ settings: {}, ...s })),
		edges: d.edges ?? [],
		...(d.options ? { options: d.options } : {}),
	}
}

/** Ports and outputs of each step, including the ones that depend on settings (see the backend's PortsFor/OutputsFor). */
export function shapes(store: DemoStore, definition: Definition): Api.ShapeItem[] {
	return [{ ...definition.trigger, id: 'trigger' }, ...definition.steps].flatMap((step) => {
		const node = nodeOf(store, step.type)
		if (!node) return []
		const s = step.settings ?? {}
		let ports = [...node.ports]
		let outputs: Api.OutputItem[] = node.outputs.map(o => ({ name: o.name, type: o.type, sensitive: o.sensitive, format: o.format ?? null }))
		if (node.id === 'avenvail.core.switch') {
			const cases = ((s.cases as { port?: string }[] | undefined) ?? []).map(c => c.port).filter((p): p is string => !!p && p !== 'default' && p !== 'error')
			ports = [...new Set(cases), 'default']
		}
		if (node.id === 'avenvail.core.set-values') {
			outputs = [...new Set(((s.values as { name?: string }[] | undefined) ?? []).map(v => v.name).filter((n): n is string => !!n))].map(name => ({ name, type: 'any', sensitive: false, format: null }))
		}
		if (node.id === 'avenvail.core.generate-value') outputs = [{ name: 'value', type: s.kind === 'number' ? 'number' : 'string', sensitive: false, format: null }]
		if (node.id === 'avenvail.ai.extract') {
			const types: Record<string, Api.WorkflowType> = { 'number': 'number', 'integer': 'number', 'boolean': 'boolean', 'text-list': 'string-list' }
			const fields = ((s.fields as { key?: string, type?: string }[] | undefined) ?? []).filter(f => f.key).map(f => ({ name: f.key!, type: types[f.type ?? ''] ?? 'string', sensitive: false, format: null }))
			outputs = [...fields, ...outputs]
		}
		if (step.onError === 'route') ports = [...ports, 'error']
		return [{ stepId: step.id, ports, outputs: outputs as Api.OutputItem[] }]
	})
}

/** The common problems the server's validator reports; enough for the editor's Problems list in the demo. */
export function validate(store: DemoStore, definition: Definition, kind: string): Api.ValidationIssue[] {
	const issues: Api.ValidationIssue[] = []
	const issue = (code: string, message: string, stepId: string | null = null, path: string | null = null) => issues.push({ severity: 'error', code, stepId, path, message })
	if (![1, 2].includes(definition.schemaVersion)) issue('schema_version_unsupported', 'schemaVersion must be 1 or 2.', null, '/schemaVersion')
	const zone = definition.options?.timeZone
	if (zone && !supportedTimeZone(zone)) issue('option_invalid', 'timeZone must be an IANA time zone, such as America/Chicago.', null, '/options/timeZone')
	const scheduleZone = definition.trigger.settings?.timeZone
	if (definition.trigger.type.startsWith('avenvail.core.schedule@') && scheduleZone && !supportedTimeZone(scheduleZone)) {
		issue('schedule_time_zone_invalid', `${scheduleZone} isn't a time zone. Use a name such as Europe/Berlin.`, 'trigger', '/timeZone')
	}
	if (definition.kind !== kind) issue('kind_mismatch', `This is a ${kind} workflow.`, null, '/kind')
	const all = [{ ...definition.trigger, id: 'trigger' }, ...definition.steps]
	const ports = new Map(shapes(store, definition).map(s => [s.stepId, s.ports]))
	for (const step of all) {
		const node = nodeOf(store, step.type)
		if (!node) {
			issue('node_unknown', `There is no step type ${step.type}.`, step.id)
			continue
		}
		if ((node.kind === 'trigger') !== (step.id === 'trigger')) issue(step.id === 'trigger' ? 'trigger_required' : 'trigger_not_allowed', step.id === 'trigger' ? 'Choose a trigger.' : 'Only the first step can be a trigger.', step.id)
		const schema = node.settings as { required?: string[], properties?: Record<string, { title?: string }> }
		for (const key of schema.required ?? []) {
			const value = step.settings?.[key]
			if (value === undefined || value === null || value === '' || (Array.isArray(value) && !value.length)) issue('setting_required', `${schema.properties?.[key]?.title ?? key} is required.`, step.id, `/${key}`)
		}
		for (const [key, value] of Object.entries(step.settings ?? {})) {
			const id = (value as { id?: unknown } | null)?.id
			if (typeof id !== 'string') continue
			const missing = !store.state.connections.some(c => c.id === id) && !store.folder(id) && !store.state.tags.some(t => t.id === id) && !store.state.fields.some(f => f.id === id)
			if (missing) issue('resource_missing', 'This no longer exists. Choose another.', step.id, `/${key}`)
		}
		if (definition.schemaVersion === 2 && node.id === 'avenvail.core.wait' && typeof step.settings?.until === 'string') {
			const { timeZone } = definitionZones(definition, store.state.me)
			if (waitInputTime(step.settings.until, timeZone.id).gap) {
				issue('wait_time_invalid', `${step.settings.until} does not exist in ${timeZone.id} due to daylight saving time. Choose another time.`, step.id, '/until')
			}
		}
		if (node.id === 'avenvail.core.switch' && Array.isArray(step.settings?.cases)) {
			(step.settings.cases as { port?: unknown }[]).forEach((c, i) => {
				if (c?.port === 'default' || c?.port === 'error') issue('switch_branch_reserved', `'${c.port}' is used by the step itself. Choose another branch name.`, step.id, `/cases/${i}/port`)
			})
		}
	}
	definition.edges.forEach((e, i) => {
		if (!all.some(s => s.id === e.from) || !all.some(s => s.id === e.to)) issue('edge_unknown_step', `The edge from '${e.from}' to '${e.to}' names a step that doesn't exist.`, null, `/edges/${i}`)
		else if (!(ports.get(e.from) ?? []).includes(e.port ?? 'next')) issue('edge_port_unknown', `'${e.from}' has no '${e.port ?? 'next'}' output.`, e.from, `/edges/${i}`)
	})
	const reachable = new Set(['trigger'])
	let grew = true
	while (grew) {
		grew = false
		for (const e of definition.edges) {
			if (reachable.has(e.from) && !reachable.has(e.to)) {
				reachable.add(e.to)
				grew = true
			}
		}
	}
	for (const step of definition.steps) if (!reachable.has(step.id)) issue('step_unreachable', 'Nothing leads to this step.', step.id)
	return issues
}

function findWorkflow(store: DemoStore, id: string) {
	const workflow = store.state.workflows.find(w => w.workflow.id === id)
	if (!workflow) throw notFound('workflow')
	return workflow
}

/** Same rule as the server: enabled, and its trigger runs on chosen files. Intake workflows aren't simulated on files here. */
export function sendable(store: DemoStore, detail: Api.WorkflowDetail) {
	if (!detail.workflow.enabled || detail.workflow.kind !== 'library' || !detail.published) return false
	return nodeOf(store, parseDefinition(detail.published).trigger.type)?.runsOnFiles === true
}

function item(store: DemoStore, detail: Api.WorkflowDetail): Api.WorkflowItem {
	const runs = store.state.runs.filter(r => r.run.workflowId === detail.workflow.id && !r.run.test)
	const last = runs[0]
	const definition = parseDefinition(detail.draft ?? detail.published)
	return {
		...detail.workflow,
		triggerType: definition.trigger.type,
		lastRun: last ? { id: last.run.id, state: last.run.state, createdAt: last.run.createdAt } : null,
		recentFailures: runs.slice(0, 20).filter(r => r.run.state === 'failed').length,
	}
}

function detail(store: DemoStore, workflow: Api.WorkflowDetail): Api.WorkflowDetail {
	const definition = parseDefinition(workflow.draft ?? workflow.published)
	return { ...workflow, ...definitionZones(definition, store.state.me), workflow: item(store, workflow), issues: validate(store, definition, workflow.workflow.kind), steps: shapes(store, definition) }
}

function runItem(run: Api.WorkflowRunDetail): Api.WorkflowRunItem {
	return run.run
}

function changed(store: DemoStore, workflow: Api.WorkflowDetail) {
	workflow.workflow.updatedAt = store.now()
	store.changed('workflows.changed', { workflowIds: [workflow.workflow.id] })
}

function createWorkflow(store: DemoStore, name: string, kind: string, incoming: Definition, layout: Api.JsonNode | null = null) {
	const definition = upgradeWorkflowDefinition(incoming)
	const now = store.now()
	const workflow: Api.WorkflowDetail = {
		workflow: { id: store.id(), kind, name, enabled: false, publishedRevision: null, draftChanged: true, triggerType: definition.trigger.type, createdAt: now, updatedAt: now, lastRun: null, recentFailures: 0, nextRunAt: null, allowAssistants: false },
		...definitionZones(definition, store.state.me),
		draft: definition as unknown as Api.JsonNode,
		published: null,
		issues: [],
		steps: [],
		layout,
	}
	store.state.workflows.push(workflow)
	store.changed('workflows.changed', { workflowIds: [workflow.workflow.id] })
	return workflow
}

/**
 * Fills a template's `{ resource }` placeholders with the chosen connections, folders, tags and fields, and its
 * `{ input }` placeholders with the values typed, leaving out inputs without a value like the server does.
 */
function bindTemplate(value: unknown, resources: Record<string, unknown>, inputs: Record<string, unknown>): unknown {
	const isInput = (v: unknown) => !!v && typeof v === 'object' && !Array.isArray(v) && Object.keys(v).length === 1 && typeof (v as { input?: unknown }).input === 'string'
	const missing = (v: unknown) => isInput(v) && (inputs[(v as { input: string }).input] ?? null) === null
	if (Array.isArray(value)) return value.filter(v => !missing(v)).map(v => bindTemplate(v, resources, inputs))
	if (value && typeof value === 'object') {
		const o = value as Record<string, unknown>
		if (Object.keys(o).length === 1 && typeof o.resource === 'string') return resources[o.resource] ?? null
		if (isInput(o)) return inputs[o.input as string]
		return Object.fromEntries(Object.entries(o).filter(([, v]) => !missing(v)).map(([k, v]) => [k, bindTemplate(v, resources, inputs)]))
	}
	return value
}

function catalogItem(slug: string): Api.TemplateItem {
	const listed = templateCatalog.find(t => t.slug === slug)
	const template = listed?.id ? libraryTemplates.get(listed.id) : undefined
	if (!listed || !template) throw new Problem(404, 'template_not_found', 'That template isn\'t installed.')
	return { ...listed, definition: template.definition as Api.JsonObject, layout: (template.layout ?? null) as Api.JsonObject | null }
}

/** Library events start the matching enabled workflows, like the server's event queue. */
export function listen(store: DemoStore) {
	return store.onLibraryEvent((event, file, detail, cause, values) => {
		for (const workflow of store.state.workflows) {
			if (!workflow.workflow.enabled || !workflow.published || !mayStart(workflow.workflow.id, cause)) continue
			const definition = parseDefinition(workflow.published)
			if (triggerAccepts(store, definition, file, event, detail, values)) startRun(store, workflow, definition, file, { test: false, cause, trigger: values })
		}
	})
}

/**
 * Gives enabled workflows that reach outside services a run history: the snapshot server couldn't reach them, so
 * their runs are simulated here, once, as if they ran when each file arrived.
 */
export async function backfill(store: DemoStore) {
	const files = [...store.liveFiles()].sort((a, b) => a.detail.createdAt.localeCompare(b.detail.createdAt))
	for (const workflow of store.state.workflows) {
		if (!workflow.workflow.enabled || !workflow.published) continue
		if (store.state.runs.some(r => r.run.workflowId === workflow.workflow.id)) continue
		const definition = parseDefinition(workflow.published)
		for (const file of files) {
			if (!triggerAccepts(store, definition, file, 'file-uploaded')) continue
			await startRunAsync(store, workflow, definition, file, { test: false, delayMs: 0, at: file.detail.createdAt }).done
		}
	}
	store.state.runs.sort((a, b) => b.run.createdAt.localeCompare(a.run.createdAt))
}

/** The demo has no mailbox to read, so no mail ever arrives or waits. */
function mailStatus(store: DemoStore, id: unknown): Api.MailStatus {
	const { workflow, published } = findWorkflow(store, id as string)
	const connection = workflow.enabled && published ? parseDefinition(published).trigger.settings?.connection as { id?: string } | undefined : undefined
	return { waiting: 0, failed: 0, problem: null, connectionId: connection?.id ?? null, ...(connection ? checkTimes(store.now()) : noChecks), lastMatchAt: null, checking: false }
}

export function workflowHandlers(store: DemoStore): HttpHandler[] {
	return [
		on(H.handleListWorkflowNodes, () => ({ items: store.catalog.nodes })),
		on(H.handleListRecentWorkflowNodes, () => ({ items: store.state.recentNodes })),
		on(H.handleListInstanceConnections, () => ({
			items: ['media@1', 'transcription@1'].map((key) => {
				const own = store.state.connections.filter(c => c.features[key])
				return { key, offers: own.map(c => c.features[key]!), services: own.map(c => ({ typeId: c.typeId, presetId: c.presetId })) }
			}),
		})),
		on(H.handleRecordRecentWorkflowNode, async ({ request }) => {
			const id = (await request.json()).id
			if (id) store.state.recentNodes = [id, ...store.state.recentNodes.filter(n => n !== id)].slice(0, 8)
			store.changed('workflow-nodes.changed')
			return { items: store.state.recentNodes }
		}),
		on(H.handleListWorkflowTemplates, () => ({ items: templateCatalog })),
		on(H.handleGetWorkflowTemplate, ({ params }) => catalogItem(params.slug)),
		on(H.handleInspectWorkflowTemplate, () => {
			throw unavailable()
		}),

		on(H.handleListWorkflows, (info) => {
			const runsOnFiles = query(info).get('runsOnFiles') === 'true'
			return { items: store.state.workflows
				.filter(w => !runsOnFiles || sendable(store, w))
				.map(w => item(store, w))
				.sort((a, b) => a.kind.localeCompare(b.kind) || a.name.localeCompare(b.name)) }
		}),
		on(H.handleCreateWorkflow, async ({ request }) => {
			const body = await request.json()
			const kind = body.kind ?? 'library'
			const definition = body.definition ? parseDefinition(body.definition) : emptyDefinition(kind)
			return item(store, createWorkflow(store, body.name?.trim() || 'New workflow', kind, definition))
		}, 201),
		on(H.handleImportWorkflow, async ({ request }) => {
			const body = await request.json()
			const template = body.templateId ? libraryTemplates.get(body.templateId) : body.template as LibraryTemplate | undefined
			if (!template?.definition) throw unavailable()
			const resources = chosenResources(store, template, body.resources ?? {})
			const given = (body.inputs ?? {}) as Record<string, unknown>
			const inputs = Object.fromEntries((template.inputs ?? []).map(i => [i.key, i.key in given ? given[i.key] ?? null : i.default ?? null]))
			const bound = parseDefinition(bindTemplate(template.definition, resources, inputs))
			return item(store, createWorkflow(store, body.name?.trim() || template.name || 'Imported workflow', bound.kind, bound, template.layout ?? null))
		}, 201),
		on(H.handleGetWorkflow, ({ params }) => detail(store, findWorkflow(store, params.id))),
		on(H.handleExportWorkflow, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			return { format: 'avenvail.workflow-template', version: 1, name: workflow.workflow.name, resources: [], definition: workflow.draft ?? workflow.published } as Api.JsonObject
		}),
		on(H.handleRenameWorkflow, async ({ params, request }) => {
			const workflow = findWorkflow(store, params.id)
			const name = (await request.json()).name?.trim()
			if (!name) throw new Problem(400, 'name_required', 'A workflow needs a name.')
			workflow.workflow.name = name
			changed(store, workflow)
			return item(store, workflow)
		}),
		on(H.handleDeleteWorkflow, ({ params }) => {
			findWorkflow(store, params.id)
			store.state.workflows = store.state.workflows.filter(w => w.workflow.id !== params.id)
			store.state.runs = store.state.runs.filter(r => r.run.workflowId !== params.id)
			store.changed('workflows.changed', { workflowIds: [params.id] })
			return undefined
		}),
		on(H.handleSaveWorkflowDraft, async ({ params, request }) => {
			const workflow = findWorkflow(store, params.id)
			const body = await request.json()
			let upgradedDefinition: Api.JsonObject | undefined
			if (body.definition && canonicalJson(body.definition) !== canonicalJson(workflow.draft)) {
				const incoming = parseDefinition(body.definition)
				workflow.draft = upgradeWorkflowDefinition(incoming)
				if (incoming.schemaVersion === 1) upgradedDefinition = workflow.draft as Api.JsonObject
			}
			if (body.layout) workflow.layout = body.layout as Api.JsonNode
			workflow.workflow.draftChanged = canonicalJson(workflow.draft) !== canonicalJson(workflow.published)
			changed(store, workflow)
			const definition = parseDefinition(workflow.draft ?? workflow.published)
			const issues = validate(store, definition, workflow.workflow.kind)
			return { valid: !issues.some(i => i.severity === 'error'), issues, steps: shapes(store, definition), upgradedDefinition }
		}),
		on(H.handleValidateWorkflow, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			const definition = parseDefinition(workflow.draft ?? workflow.published)
			const issues = validate(store, definition, workflow.workflow.kind)
			return { valid: !issues.some(i => i.severity === 'error'), issues, steps: shapes(store, definition) }
		}),
		on(H.handlePublishWorkflow, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			const definition = parseDefinition(workflow.draft ?? workflow.published)
			const issues = validate(store, definition, workflow.workflow.kind)
			if (issues.some(i => i.severity === 'error')) throw new Problem(400, 'workflow_invalid', 'Fix the problems first.', { issues })
			if (workflow.published && !workflow.workflow.draftChanged) return item(store, workflow)
			workflow.published = definition as unknown as Api.JsonNode
			workflow.draft = structuredClone(definition) as unknown as Api.JsonNode
			workflow.workflow.publishedRevision = (workflow.workflow.publishedRevision ?? 0) + 1
			workflow.workflow.draftChanged = false
			changed(store, workflow)
			return item(store, workflow)
		}),
		on(H.handleDiscardWorkflowDraft, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			if (!workflow.published) throw new Problem(409, 'nothing_published', 'This workflow has never been published.')
			workflow.draft = structuredClone(workflow.published)
			workflow.workflow.draftChanged = false
			changed(store, workflow)
			return item(store, workflow)
		}),
		on(H.handleEnableWorkflow, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			if (!workflow.published) throw new Problem(409, 'workflow_not_published', 'Publish the workflow before turning it on.')
			workflow.workflow.enabled = true
			changed(store, workflow)
			return item(store, workflow)
		}),
		on(H.handleDisableWorkflow, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			workflow.workflow.enabled = false
			changed(store, workflow)
			return item(store, workflow)
		}),
		on(H.handleGetWorkflowMail, ({ params }) => mailStatus(store, params.id)),
		on(H.handleDiscardWorkflowMail, ({ params }) => mailStatus(store, params.id)),
		on(H.handleRetryWorkflowMail, ({ params }) => mailStatus(store, params.id)),
		on(H.handleCheckWorkflowMail, ({ params }) => mailStatus(store, params.id)),
		on(H.handleListWorkflowMail, () => ({ items: [] })),
		on(H.handlePreviewWorkflowMail, ({ params }) => {
			const workflow = findWorkflow(store, params.id)
			const settings = parseDefinition(workflow.draft ?? workflow.published).trigger.settings ?? {}
			if (!settings.connection || !settings.folder) throw new Problem(422, 'mail_preview_trigger_invalid', 'Fill in the trigger\'s settings before previewing emails.')
			return { items: previewEmails(settings, store.now()) }
		}),
		on(H.handleContinueWorkflowMail, () => {
			throw new Problem(409, 'mail_not_stopped', 'This workflow is already reading new mail.')
		}),
		on(H.handleGetWorkflowWebhook, () => ({ exists: false, createdAt: null, lastUsedAt: null })),

		on(H.handleRunWorkflow, async ({ params, request }) => {
			const workflow = findWorkflow(store, params.id)
			if (!workflow.published || !workflow.workflow.enabled) throw new Problem(409, 'workflow_disabled', 'Publish and enable the workflow before running it.')
			if (!sendable(store, workflow)) throw new Problem(409, 'workflow_not_for_files', 'This workflow\'s trigger can\'t run on chosen files.')
			const definition = parseDefinition(workflow.published)
			const ids = (await request.json()).fileIds ?? []
			const runs = ids.map(id => ({ fileId: id, runId: startRun(store, workflow, definition, requireFile(store, id), { test: false }).run.id }))
			return { runs, skipped: [] }
		}),
		on(H.handleTestWorkflow, async ({ params, request }) => {
			const workflow = findWorkflow(store, params.id)
			const definition = parseDefinition(workflow.draft ?? workflow.published)
			const issues = validate(store, definition, workflow.workflow.kind)
			if (issues.some(i => i.severity === 'error')) throw new Problem(400, 'workflow_invalid', 'Fix the problems first.', { issues })
			const body = await request.json()
			const file = body.fileId ? requireFile(store, body.fileId) : null
			const email = body.email ? emailValues(store.now(), body.email) : null
			if (body.email && !email) throw new Problem(400, 'test_email_unknown', 'Choose the email from the list again.')
			const run = startRun(store, workflow, definition, file, { test: true, externalProcessing: !!body.externalProcessing, externalMutations: !!body.externalMutations, tagId: body.tagId, trigger: email ?? (body.body === undefined ? undefined : { body: body.body }) })
			return { runId: run.run.id }
		}),
		on(H.handleListWorkflowRuns, ({ params }) => ({ items: store.state.runs.filter(r => r.run.workflowId === params.id).map(runItem) })),
		on(H.handleGetWorkflowRun, ({ params }) => {
			const run = store.state.runs.find(r => r.run.id === params.id)
			if (!run) throw notFound('run')
			return run
		}),
		on(H.handleCancelWorkflowRun, ({ params }) => {
			const run = store.state.runs.find(r => r.run.id === params.id)
			if (!run) throw notFound('run')
			if (!isTerminal(run.run.state)) run.run.cancelRequested = true
			return run.run
		}),
		on(H.handleRetryWorkflowRun, ({ params }) => {
			const run = store.state.runs.find(r => r.run.id === params.id)
			if (!run) throw notFound('run')
			if (run.run.test || !run.run.retryable) throw new Problem(409, 'run_not_retryable', 'Only a failed run of a live workflow can be retried.')
			const workflow = findWorkflow(store, run.run.workflowId)
			const file = run.run.subjectFileId ? store.file(run.run.subjectFileId) : null
			return startRun(store, workflow, parseDefinition(run.definition), file, { test: false }).run
		}),
		on(H.handleDeleteWorkflowRunHistory, ({ params }) => {
			const run = store.state.runs.find(r => r.run.id === params.id)
			if (!run) throw notFound('run')
			run.history = []
			run.run.historyDeleted = true
			store.changed('runs.changed', { runIds: [run.run.id] })
			return undefined
		}),
		on(H.handleListQuarantine, () => []),
	]
}
