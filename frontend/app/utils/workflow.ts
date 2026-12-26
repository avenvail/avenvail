import type { StatusStyle } from './status'
import type * as Api from '~/api/generated'
import type { FieldDefinition, FieldType, Refine } from '../composables/useApi'

export type TextFormat = 'plain' | 'markdown' | 'json'

export type ValueType = Api.WorkflowType
export type RunState = Api.WorkflowRunItem['state']
export type StepState = Api.StepItem['state']

export interface SettingSchema {
	'type'?: string
	'x-type': ValueType
	'x-nullable'?: boolean
	'x-bindable'?: boolean
	'x-advanced'?: boolean
	'x-multiline'?: boolean
	'x-secret'?: boolean
	'x-capability'?: string
	'x-capability-version'?: number
	'x-features'?: string[]
	'x-accepts'?: string[]
	'x-capability-when'?: { setting: string, equals: unknown, capability: string, version: number, features: string[] }[]
	'x-editor'?: string
	'x-connection-options'?: { list: string, connection: string, filterBy?: string | null, ignoreCase?: boolean }
	'x-editor-with'?: string[]
	'x-group'?: string
	'x-visible-when'?: { setting: string, equals: unknown }
	'x-placeholder'?: string
	'x-unit'?: string
	'x-placeholder-when'?: { setting: string, equals: unknown, text: string }[]
	'x-choices'?: { value: unknown, label: string, help?: string | null, workflowKind?: string | null }[]
	'x-summary'?: boolean
	'x-span'?: 'half'
	'x-format'?: TextFormat
	'x-format-when'?: { connection: string, feature: string }
	'title'?: string
	'description'?: string
	'enum'?: string[]
	'default'?: unknown
	'minimum'?: number
	'maximum'?: number
	'maxLength'?: number
	'maxItems'?: number
	'pattern'?: string
	'items'?: ObjectSchema | { type: string }
	'properties'?: Record<string, SettingSchema>
	'required'?: string[]
}

export interface ObjectSchema {
	type: 'object'
	properties: Record<string, SettingSchema>
	required?: string[]
}

export type OnError = 'fail' | 'continue' | 'route'

export interface StepDefinition {
	id: string
	type: string
	name?: string
	settings: Record<string, unknown>
	onError?: OnError
}

export interface EdgeDefinition {
	from: string
	port?: string
	to: string
}

export interface WorkflowDefinition {
	schemaVersion: 1 | 2
	kind: string
	trigger: { type: string, settings?: Record<string, unknown> }
	steps: StepDefinition[]
	edges: EdgeDefinition[]
	options?: Record<string, unknown>
}

export interface WorkflowLayout {
	positions?: Record<string, { x: number, y: number }>
}

/** An output as a validated draft reports it, or as its step declares it with a label and description. */
export type NodeOutput = Api.OutputItem & Partial<Api.NodeOutput>
export type SettingGroup = Api.SettingGroup
export type NodeItem = Refine<Api.NodeItem, { settings: ObjectSchema }>
export type ValidationIssue = Api.ValidationIssue
export type StepShape = Api.ShapeItem
export type ValidationResponse = Api.ValidationResponse
export type WorkflowItem = Api.WorkflowItem
export type WorkflowDetail = Refine<Api.WorkflowDetail, { draft: WorkflowDefinition, published: WorkflowDefinition | null, layout: WorkflowLayout | null }>
export type TemplateResource = Api.ResourceItem
export type TemplateResourceType = TemplateResource['type']
export type TemplateItem = Api.TemplateItem
export type RunItem = Api.WorkflowRunItem
export type ReservationItem = Api.ReservationItem
export type ReservationState = ReservationItem['state']
export type QuarantineItem = Api.QuarantineItem
export type StepItem = Api.StepItem
export type HistoryItem = Api.HistoryItem
export type RunDetail = Refine<Api.WorkflowRunDetail, { definition: WorkflowDefinition }>

export const triggerId = 'trigger'
export const errorPort = 'error'
const emailTrigger = 'avenvail.core.email-received'

export const nodeCategories = ['triggers', 'files', 'images', 'video-and-audio', 'ai-and-text', 'data', 'logic', 'share-and-notify', 'calendars-and-tasks', 'storage', 'smart-home'] as const

export const nodeCategoryIcons: Record<string, string> = {
	'triggers': 'i-lucide-zap',
	'files': 'i-lucide-folder',
	'images': 'i-lucide-image',
	'video-and-audio': 'i-lucide-film',
	'ai-and-text': 'i-lucide-sparkles',
	'data': 'i-lucide-database',
	'logic': 'i-lucide-git-branch',
	'share-and-notify': 'i-lucide-send',
	'calendars-and-tasks': 'i-lucide-calendar-check',
	'storage': 'i-lucide-cloud',
	'smart-home': 'i-lucide-house',
}

export const openRunStates: RunState[] = ['queued', 'running', 'retrying', 'waiting', 'needs_attention', 'canceling']

export const runStatus: Record<RunState, StatusStyle> = {
	queued: { color: 'neutral', icon: 'i-lucide-clock' },
	running: { color: 'info', icon: 'i-lucide-loader-circle' },
	retrying: { color: 'warning', icon: 'i-lucide-rotate-cw' },
	waiting: { color: 'neutral', icon: 'i-lucide-hourglass' },
	needs_attention: { color: 'warning', icon: 'i-lucide-hand' },
	canceling: { color: 'neutral', icon: 'i-lucide-circle-x' },
	succeeded: { color: 'success', icon: 'i-lucide-check' },
	completed_with_errors: { color: 'warning', icon: 'i-lucide-triangle-alert' },
	failed: { color: 'error', icon: 'i-lucide-circle-alert' },
	canceled: { color: 'neutral', icon: 'i-lucide-circle-x' },
}

export const stepStatus: Record<StepState, StatusStyle> = {
	pending: { color: 'neutral', icon: 'i-lucide-circle-dashed' },
	ready: { color: 'neutral', icon: 'i-lucide-clock' },
	running: { color: 'info', icon: 'i-lucide-loader-circle' },
	retrying: { color: 'warning', icon: 'i-lucide-rotate-cw' },
	waiting: { color: 'neutral', icon: 'i-lucide-hourglass' },
	needs_confirmation: { color: 'warning', icon: 'i-lucide-hand' },
	succeeded: { color: 'success', icon: 'i-lucide-check' },
	failed: { color: 'error', icon: 'i-lucide-circle-alert' },
	skipped: { color: 'neutral', icon: 'i-lucide-circle-slash' },
	canceled: { color: 'neutral', icon: 'i-lucide-circle-x' },
}

/** Fields of the file, folder and tag values every run sees (Avenvail.Plugins WorkflowFile). */
export const valueFields: Partial<Record<ValueType, [string, ValueType][]>> = {
	'file': [
		['id', 'string'], ['name', 'string'], ['originalName', 'string'], ['extension', 'string'], ['mimeType', 'string'], ['category', 'string'],
		['size', 'number'], ['createdAt', 'date-time'], ['takenAt', 'date-time'], ['width', 'number'], ['height', 'number'],
		['folder', 'folder'], ['tags', 'list'], ['attachments', 'list'], ['revision', 'number'],
	],
	'content': [
		['id', 'string'], ['name', 'string'], ['extension', 'string'], ['mimeType', 'string'], ['category', 'string'], ['size', 'number'],
		['sha256', 'string'], ['width', 'number'], ['height', 'number'], ['takenAt', 'date-time'], ['receivedAt', 'date-time'], ['pending', 'string'],
	],
	'folder': [['id', 'string'], ['name', 'string'], ['path', 'string']],
	'tag': [['id', 'string'], ['name', 'string']],
	'attachment': [['id', 'string'], ['name', 'string'], ['kind', 'string'], ['size', 'number'], ['createdAt', 'date-time']],
	'working-attachment': [['id', 'string'], ['name', 'string'], ['kind', 'string'], ['size', 'number']],
}

/** The email a file was saved from (Avenvail.Plugins SourceEmail). Other files have no email value at all. */
const emailFields: [string, ValueType, string][] = [
	['from', 'string', 'emailFrom'], ['fromName', 'string', 'emailFromName'], ['subject', 'string', 'emailSubject'], ['date', 'date-time', 'emailDate'], ['messageId', 'string', 'emailMessageId'],
]

const fieldValueTypes: Record<FieldType, ValueType> = {
	'text': 'string',
	'long-text': 'string',
	'number': 'number',
	'date': 'string',
	'boolean': 'boolean',
	'choice': 'string',
	'list': 'string-list',
	'link': 'string',
}

export const runFields: [string, ValueType][] = [['id', 'string'], ['startedAt', 'date-time'], ['workflowId', 'string'], ['test', 'boolean']]
export const ownerFields: [string, ValueType][] = [['id', 'string'], ['username', 'string']]

export type Binding = { ref: string } | { template: string }

const namedPorts = ['true', 'false', 'default', 'error', 'yes', 'no', 'unsure', 'no-text', 'no-speech', 'none-found']

/** What the canvas calls a port: built-in ports by their translated name, others, such as Switch branches, as they are. */
export function portName(t: (key: string) => string, port: string) {
	return namedPorts.includes(port) ? t(`automations.ports.${port}`) : port
}

export function isRefBinding(value: unknown): value is { ref: string } {
	return !!value && typeof value === 'object' && !Array.isArray(value) && typeof (value as { ref?: unknown }).ref === 'string' && Object.keys(value).length === 1
}

export function isTemplate(value: unknown): value is { template: string } {
	return !!value && typeof value === 'object' && !Array.isArray(value) && typeof (value as { template?: unknown }).template === 'string' && Object.keys(value).length === 1
}

/** Mirrors WorkflowValidator.Compatible on the server. */
export function compatible(want: ValueType, have: ValueType) {
	if (want === 'text') return have === 'string' || have === 'attachment' || have === 'working-attachment' || have === 'file' || have === 'text' || have === 'any'
	return want === 'any' || have === 'any' || want === have
}

/** Formats that hold structured data rather than words, so a text setting would read their markup. Same as the server's. */
const structuredFormats = new Set(['transcript-segments'])

/** Whether a value fits a setting: its type, and its declared format when the setting reads only some formats. */
export function choiceFits(want: ValueType, accepts: string[] | undefined, choice: Pick<ValueChoice, 'type' | 'format'>) {
	return compatible(want, choice.type) && formatFits(accepts, choice.format)
}

/** Whether a value's declared format is one the setting reads. Settings without x-accepts and values without a format always fit. */
export function formatFits(accepts: string[] | undefined, format: string | null | undefined) {
	return !accepts?.length || !format || accepts.includes(format)
}

/** A list setting whose items are a single value rather than an object of fields. */
export function scalarItem(schema: SettingSchema): SettingSchema | null {
	const items = schema.items as ObjectSchema | undefined
	if (!items?.properties) return null
	const keys = Object.keys(items.properties)
	return keys.length === 1 && keys[0] === 'item' ? items.properties.item! : null
}

/** Whether an email starts the workflow. Its runs have no file, only the original message as content. */
export function startsFromEmail(definition: Pick<WorkflowDefinition, 'trigger'>) {
	return triggeredByEmail(definition.trigger.type)
}

export function triggeredByEmail(triggerType: string | null) {
	return triggerType?.startsWith(`${emailTrigger}@`) ?? false
}

/** The run history a workflow keeps when it doesn't choose. Same as WorkflowDefinition.DefaultHistory on the server. */
export function defaultHistory(definition: Pick<WorkflowDefinition, 'trigger'>) {
	return startsFromEmail(definition) ? 'minimal' : 'standard'
}

const plainEmailValues = new Set(['receivedAt', 'textTruncated', 'attachmentCount'])
const templateTag = /\{\{(.*?)\}\}/gs
const templatePath = /\b(trigger|steps)\.([\w-]+)/g
const fileEmailPath = /\b(?:subject|trigger\.file|steps\.[\w-]+\.(?:file|original))\.email\b/

const jsonTag = /^\s*([\w.-]+)\s*\|(?:.*\|)?\s*json\b/s

type SchemaPart = Partial<Pick<SettingSchema, 'x-type' | 'properties' | 'items'>>

/**
 * What a step's settings read: names of trigger values, ids of earlier steps, and whether that includes the email a file
 * came from. A whole file includes it as JSON or in a setting that takes any value; elsewhere only its id, name or text is used.
 */
function reads(settings: unknown, schema: SchemaPart | undefined, holdsFile: (path: string) => boolean, found = { trigger: new Set<string>(), steps: new Set<string>(), fileEmail: false }) {
	if (isRefBinding(settings) || isTemplate(settings)) {
		const texts = isRefBinding(settings) ? [settings.ref] : [...settings.template.matchAll(templateTag)].map(m => m[1]!)
		const whole = isRefBinding(settings) ? (schema?.['x-type'] === 'any' ? texts : []) : texts.flatMap(text => jsonTag.exec(text)?.[1] ?? [])
		found.fileEmail ||= texts.some(text => fileEmailPath.test(text)) || whole.some(holdsFile)
		for (const [, source, name] of texts.flatMap(text => [...text.matchAll(templatePath)])) found[source as 'trigger' | 'steps'].add(name!)
	}
	else if (settings && typeof settings === 'object') {
		for (const [key, value] of Object.entries(settings)) reads(value, Array.isArray(settings) ? schema?.items as SchemaPart | undefined : schema?.properties?.[key], holdsFile, found)
	}
	return found
}

/** Whether a step reads the email that started the run or that a file came from, directly or through what earlier steps made of it. */
export function readsEmail(definition: WorkflowDefinition, stepId: string, nodeOf: (id: string) => Pick<NodeItem, 'settings' | 'outputs'> | null | undefined) {
	const fromEmail = startsFromEmail(definition)
	const holdsFile = (path: string) => {
		if (path === 'subject' || (fromEmail && path === triggerId)) return true
		const parts = path.split('.')
		const [id, output, ...rest] = parts[0] === 'steps' ? parts.slice(1) : parts
		return !rest.length && !!nodeOf(id ?? '')?.outputs.some(o => o.type === 'file' && (!output || o.name === output))
	}
	const seen = new Set<string>()
	const pending = [stepId]
	while (pending.length) {
		const id = pending.pop()!
		if (seen.has(id)) continue
		seen.add(id)
		const used = reads(definition.steps.find(s => s.id === id)?.settings, nodeOf(id)?.settings, holdsFile)
		if (used.fileEmail || (fromEmail && [...used.trigger].some(name => !plainEmailValues.has(name)))) return true
		pending.push(...used.steps)
	}
	return false
}

/** The label of a value in the email a file came from, such as "emailMessageId" for "subject.email.messageId". */
export function fileEmailLabel(path: string) {
	return fileEmailPath.test(path) ? emailFields.find(([name]) => path.endsWith(`.email.${name}`))?.[2] : undefined
}

export class WorkflowGraph {
	readonly parents = new Map<string, EdgeDefinition[]>()
	readonly children = new Map<string, EdgeDefinition[]>()

	constructor(readonly definition: WorkflowDefinition) {
		for (const id of this.ids) {
			this.parents.set(id, [])
			this.children.set(id, [])
		}
		for (const edge of definition.edges) {
			this.children.get(edge.from)?.push(edge)
			this.parents.get(edge.to)?.push(edge)
		}
	}

	get ids() {
		return [triggerId, ...this.definition.steps.map(s => s.id)]
	}

	step(id: string): StepDefinition | undefined {
		if (id === triggerId) return { id: triggerId, type: this.definition.trigger.type, settings: this.definition.trigger.settings ?? {} }
		return this.definition.steps.find(s => s.id === id)
	}

	/** Ancestors with their distance, nearest first. */
	ancestors(id: string): Map<string, number> {
		const result = new Map<string, number>()
		let frontier = [id]
		let distance = 0
		while (frontier.length) {
			distance++
			const next: string[] = []
			for (const current of frontier) {
				for (const edge of this.parents.get(current) ?? []) {
					if (!result.has(edge.from) && edge.from !== id) {
						result.set(edge.from, distance)
						next.push(edge.from)
					}
				}
			}
			frontier = next
		}
		return result
	}

	reachable(from: string, without?: string): Set<string> {
		const seen = new Set<string>()
		const pending = from === without ? [] : [from]
		while (pending.length) {
			const current = pending.pop()!
			if (seen.has(current)) continue
			seen.add(current)
			for (const edge of this.children.get(current) ?? []) {
				if (edge.to !== without) pending.push(edge.to)
			}
		}
		return seen
	}

	/** Whether every path from the trigger to `id` passes `source`. */
	dominates(source: string, id: string) {
		return source === triggerId || !this.reachable(triggerId, source).has(id)
	}

	wouldCycle(from: string, to: string) {
		return from === to || this.reachable(to).has(from)
	}

	/** Columns by longest path from the trigger; steps nothing leads to go after. */
	layers(): Map<string, number> {
		const result = new Map<string, number>()
		const visiting = new Set<string>()
		const depth = (id: string): number => {
			const known = result.get(id)
			if (known !== undefined) return known
			if (visiting.has(id)) return 0
			visiting.add(id)
			const parents = this.parents.get(id) ?? []
			const value = id === triggerId || parents.length === 0 ? 0 : Math.max(...parents.map(p => depth(p.from) + 1))
			visiting.delete(id)
			result.set(id, value)
			return value
		}
		for (const id of this.ids) depth(id)
		const orphan = Math.max(0, ...result.values()) + 1
		for (const id of this.ids) {
			if (id !== triggerId && (this.parents.get(id) ?? []).length === 0) result.set(id, orphan)
		}
		return result
	}

	/** Steps in reading order: by column, then in the order branches leave their parents. */
	ordered(): string[] {
		const layers = this.layers()
		const rank = new Map<string, number>()
		let counter = 0
		const visit = (id: string) => {
			if (rank.has(id)) return
			rank.set(id, counter++)
			for (const edge of this.children.get(id) ?? []) visit(edge.to)
		}
		visit(triggerId)
		for (const id of this.ids) visit(id)
		return this.ids.sort((a, b) => (layers.get(a)! - layers.get(b)!) || (rank.get(a)! - rank.get(b)!))
	}
}

/** Step positions by layer: left to right, or top to bottom when vertical. */
export function layoutGraph(graph: WorkflowGraph, size = { width: 240, height: 72, gapX: 100, gapY: 36 }, vertical = false) {
	const layers = graph.layers()
	const columns = new Map<number, string[]>()
	for (const id of graph.ordered()) {
		const layer = layers.get(id)!
		columns.set(layer, [...(columns.get(layer) ?? []), id])
	}
	const tallest = Math.max(1, ...[...columns.values()].map(c => c.length))
	const positions = new Map<string, { x: number, y: number }>()
	if (vertical) {
		for (const [layer, ids] of columns) {
			const offset = ((tallest - ids.length) * (size.width + size.gapY)) / 2
			ids.forEach((id, i) => positions.set(id, { x: offset + i * (size.width + size.gapY), y: layer * (size.height + size.gapY + 24) }))
		}
		return positions
	}
	for (const [layer, ids] of columns) {
		const offset = ((tallest - ids.length) * (size.height + size.gapY)) / 2
		ids.forEach((id, i) => positions.set(id, { x: layer * (size.width + size.gapX), y: offset + i * (size.height + size.gapY) }))
	}
	return positions
}

export function newStepId(definition: WorkflowDefinition, nodeId: string) {
	const base = (nodeId.split('.').pop() ?? 'step').toLowerCase().replace(/[^a-z0-9-]/g, '-').slice(0, 30) || 'step'
	const taken = new Set([triggerId, ...definition.steps.map(s => s.id)])
	if (!taken.has(base)) return base
	for (let i = 2; ; i++) {
		if (!taken.has(`${base}-${i}`)) return `${base}-${i}`
	}
}

export interface ValueChoice {
	path: string
	type: ValueType
	source: string
	label: string
	mayBeMissing: boolean
	/** What the value holds, such as transcript-segments, when its step declares it. */
	format?: string | null
	title?: string | null
	description?: string | null
	children?: ValueChoice[]
}

function expand(path: string, type: ValueType, source: string, label: string, mayBeMissing: boolean, depth = 0): ValueChoice {
	const fields = depth < 2 ? valueFields[type] : undefined
	const children = fields?.map(([name, fieldType]) => expand(`${path}.${name}`, fieldType, source, name, mayBeMissing, depth + 1))
	if (type === 'file') {
		children?.push({
			path: `${path}.email`,
			type: 'object',
			source,
			label: 'sourceEmail',
			mayBeMissing: true,
			children: emailFields.map(([name, fieldType, label]) => expand(`${path}.email.${name}`, fieldType, source, label, true, depth + 2)),
		})
	}
	return {
		path,
		type,
		source,
		label,
		mayBeMissing,
		children,
	}
}

/** Values a step can read: its ancestors' outputs, the subject when runs have one, the run and the owner. Nearest sources come first. */
export function valuesFor(graph: WorkflowGraph, stepId: string, outputsOf: (id: string) => NodeOutput[], fields: FieldDefinition[] = []): ValueChoice[] {
	const subject = expand('subject', 'file', 'subject', 'subject', false)
	if (fields.length) {
		subject.children!.push({
			path: 'subject.fields',
			type: 'object',
			source: 'subject',
			label: 'fields',
			mayBeMissing: false,
			children: fields.map(f => ({ path: `subject.fields.${f.id}`, type: fieldValueTypes[f.type], source: 'subject', label: f.label, mayBeMissing: true })),
		})
	}
	const result: ValueChoice[] = startsFromEmail(graph.definition) ? [] : [subject]
	const ancestors = [...graph.ancestors(stepId)].sort((a, b) => a[1] - b[1])
	for (const [source] of ancestors) {
		const step = graph.step(source)
		if (!step) continue
		const conditional = !graph.dominates(source, stepId) || step.onError === 'continue'
		const via = (error: boolean) => (graph.children.get(source) ?? []).some(e => (e.port === errorPort) === error && graph.reachable(e.to).has(stepId))
		const viaError = step.onError === 'route' && via(true)
		const outputs: ValueChoice[] = outputsOf(source).map(o => ({
			...(source === triggerId
				? expand(`trigger.${o.name}`, o.type, source, o.name, false)
				: expand(`steps.${source}.${o.name}`, o.type, source, o.name, conditional || viaError)),
			format: o.format,
			title: o.label,
			description: o.description,
		}))
		if (viaError) {
			const missing = conditional || via(false)
			outputs.push(expand(`steps.${source}.error.code`, 'string', source, 'error.code', missing), expand(`steps.${source}.error.message`, 'string', source, 'error.message', missing))
		}
		result.push(...outputs)
	}
	result.push(...runFields.map(([name, type]) => expand(`run.${name}`, type, 'run', name, false)))
	result.push(...ownerFields.map(([name, type]) => expand(`owner.${name}`, type, 'owner', name, false)))
	return result
}

export function filterChoices(choices: ValueChoice[], want: ValueType, accepts?: string[]): ValueChoice[] {
	const result: ValueChoice[] = []
	for (const choice of choices) {
		const children = choice.children ? filterChoices(choice.children, want, accepts) : undefined
		if (choiceFits(want, accepts, choice) || children?.length) result.push({ ...choice, children: children?.length ? children : undefined })
	}
	return result
}

export function findChoice(choices: ValueChoice[], path: string): ValueChoice | undefined {
	for (const choice of choices) {
		if (choice.path === path) return choice
		const nested = choice.children && findChoice(choice.children, path)
		if (nested) return nested
	}
}

/** The nearest compatible value for a required input: a target gets the subject when there is one, others the closest exact-type output. */
export function suggestValue(choices: ValueChoice[], want: ValueType, accepts?: string[]): string | null {
	if (want === 'any') return null
	if (want === 'file' && choices.some(c => c.source === 'subject')) return 'subject'
	if (want === 'text') {
		const text = choices.find(c => (c.type === 'attachment' || c.type === 'working-attachment') && c.source !== 'subject' && !c.mayBeMissing
			&& choiceFits(want, accepts, c) && (!!accepts?.length || !c.format || !structuredFormats.has(c.format)))
		return text?.path ?? null
	}
	const exact = choices.find(c => c.source !== 'subject' && c.source !== 'run' && c.source !== 'owner' && c.type === want && !c.mayBeMissing && choiceFits(want, accepts, c))
	return exact?.path ?? null
}

export function pointer(base: string, segment: string | number) {
	return `${base}/${String(segment).replace(/~/g, '~0').replace(/\//g, '~1')}`
}

export type SettingEntry = [string, SettingSchema]

export interface InspectorSection {
	id: string
	kind: 'input' | 'main' | 'group' | 'advanced'
	group?: SettingGroup
	fields: SettingEntry[]
}

const inputTypes = new Set<ValueType>(['content', 'file', 'attachment', 'working-attachment'])

function current(settings: Record<string, unknown>, properties: Record<string, SettingSchema> | undefined, key: string) {
	return JSON.stringify(settings[key] ?? properties?.[key]?.default ?? null)
}

export function isVisible(schema: SettingSchema, settings: Record<string, unknown>, properties?: Record<string, SettingSchema>, depth = 0): boolean {
	const when = schema['x-visible-when']
	if (!when) return true
	if (current(settings, properties, when.setting) !== JSON.stringify(when.equals ?? null)) return false
	const gate = properties?.[when.setting]
	return !gate || depth > 4 || isVisible(gate, settings, properties, depth + 1)
}

export interface CapabilityNeed {
	capability: string
	version: number
	features: string[]
}

/** Every capability a connection setting may ask for, its own first. */
export function capabilityOptions(schema: SettingSchema): CapabilityNeed[] {
	if (!schema['x-capability']) return []
	return [
		{ capability: schema['x-capability'], version: schema['x-capability-version'] ?? 1, features: schema['x-features'] ?? [] },
		...(schema['x-capability-when'] ?? []).map(w => ({ capability: w.capability, version: w.version, features: w.features })),
	]
}

/** What a connection setting asks for with these settings. Mirrors SettingSpec.ConnectionFor on the server. */
export function capabilityFor(schema: SettingSchema, settings: Record<string, unknown>, properties?: Record<string, SettingSchema>): CapabilityNeed | undefined {
	for (const when of schema['x-capability-when'] ?? []) {
		if (current(settings, properties, when.setting) === JSON.stringify(when.equals ?? null)) return { capability: when.capability, version: when.version, features: when.features }
	}
	return capabilityOptions(schema)[0]
}

export function placeholderFor(schema: SettingSchema, settings: Record<string, unknown>, properties?: Record<string, SettingSchema>) {
	for (const when of schema['x-placeholder-when'] ?? []) {
		if (current(settings, properties, when.setting) === JSON.stringify(when.equals ?? null)) return when.text
	}
	return schema['x-placeholder'] ?? undefined
}

/** Whether a setting holds something other than its default. */
export function isConfigured(value: unknown, schema: SettingSchema) {
	if (value === undefined || value === null || value === '') return false
	if (Array.isArray(value)) return value.length > 0
	if (schema.default !== undefined && JSON.stringify(value) === JSON.stringify(schema.default)) return false
	if (schema['x-type'] === 'boolean' && value === false && schema.default === undefined) return false
	return true
}

/** The inspector's sections: inputs, the main settings, the node's groups in order, then Advanced. */
export function inspectorSections(node: NodeItem): InspectorSection[] {
	const properties = Object.entries(node.settings.properties ?? {})
	const consumed = new Set(properties.flatMap(([, s]) => s['x-editor-with'] ?? []))
	const required = new Set(node.settings.required ?? [])
	const groups = node.groups ?? []
	const known = new Set(groups.map(g => g.id))
	const shown = properties.filter(([key]) => !consumed.has(key))
	const ungrouped = shown.filter(([, s]) => !s['x-advanced'] && !(s['x-group'] && known.has(s['x-group'])))
	const byRequired = (entries: SettingEntry[]) => [...entries.filter(([k]) => required.has(k)), ...entries.filter(([k]) => !required.has(k))]
	const sections: InspectorSection[] = [
		{ id: 'input', kind: 'input', fields: byRequired(ungrouped.filter(([, s]) => inputTypes.has(s['x-type']))) },
		{ id: 'main', kind: 'main', fields: byRequired(ungrouped.filter(([, s]) => !inputTypes.has(s['x-type']))) },
		...groups.map(group => ({
			id: group.id,
			kind: 'group' as const,
			group,
			fields: shown.filter(([, s]) => s['x-group'] === group.id && (!s['x-advanced'] || !group.collapsible)),
		})),
		{ id: 'advanced', kind: 'advanced', fields: shown.filter(([, s]) => s['x-advanced'] && !(s['x-group'] && known.has(s['x-group']) && !groups.find(g => g.id === s['x-group'])?.collapsible)) },
	]
	return sections.filter(s => s.fields.length || s.kind === 'advanced')
}

export const TEMPLATE_CREATE = '__create__'
export const TEMPLATE_NONE = '__none__'

/** The import request's resources: an existing id, one to create, or nothing. */
export function templateResources(choices: Record<string, string | undefined>) {
	return Object.fromEntries(Object.entries(choices).map(([key, value]) => [
		key,
		!value || value === TEMPLATE_NONE ? null : value === TEMPLATE_CREATE ? { create: true } : { id: value },
	]))
}

export function downloadJson(value: unknown, name: string) {
	const url = URL.createObjectURL(new Blob([JSON.stringify(value, null, 2) + '\n'], { type: 'application/json' }))
	const a = document.createElement('a')
	a.href = url
	a.download = name
	a.click()
	setTimeout(() => URL.revokeObjectURL(url), 1000)
}

/** A test's webhook body as typed: JSON when it parses, otherwise the text, or nothing when empty. */
export function sampleValue(text: string): unknown {
	const trimmed = text.trim()
	if (!trimmed) return undefined
	try {
		return JSON.parse(trimmed)
	}
	catch {
		return text
	}
}

export function webhookCurl(url: string) {
	return `curl -X POST -H 'Content-Type: application/json' -d '{"name":"value"}' '${url}'`
}
