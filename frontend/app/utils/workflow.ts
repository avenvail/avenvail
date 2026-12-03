import type { StatusStyle } from './status'
import type { FieldDefinition, FieldType } from '../composables/useApi'

export type TextFormat = 'plain' | 'markdown' | 'json'

export type ValueType = 'any' | 'string' | 'number' | 'boolean' | 'date-time' | 'duration' | 'string-list' | 'object' | 'list' | 'file' | 'folder' | 'tag' | 'content' | 'field' | 'text' | 'attachment' | 'working-attachment' | 'connection'

export type RunState = 'queued' | 'running' | 'retrying' | 'waiting' | 'needs_attention' | 'canceling' | 'succeeded' | 'completed_with_errors' | 'failed' | 'canceled'
export type StepState = 'pending' | 'ready' | 'running' | 'retrying' | 'waiting' | 'needs_confirmation' | 'succeeded' | 'failed' | 'skipped' | 'canceled'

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
  'x-capability-when'?: { setting: string, equals: unknown, capability: string, version: number, features: string[] }[]
  'x-editor'?: string
  'x-editor-with'?: string[]
  'x-group'?: string
  'x-visible-when'?: { setting: string, equals: unknown }
  'x-placeholder'?: string
  'x-placeholder-when'?: { setting: string, equals: unknown, text: string }[]
  'x-choices'?: { value: unknown, label: string, help?: string | null, workflowKind?: string | null }[]
  'x-summary'?: boolean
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

export interface NodeOutput {
  name: string
  type: ValueType
  sensitive?: boolean
  label?: string | null
  description?: string | null
  mayBeEmpty?: boolean
  example?: string | null
}

export interface SettingGroup {
  id: string
  label: string
  collapsible: boolean
  help?: string | null
  emptySummary?: string | null
  advanced?: boolean
  columns?: number
  addOptional?: boolean
}

export interface NodeItem {
  type: string
  id: string
  version: number
  kind: 'trigger' | 'action' | 'condition' | 'transform' | 'content' | 'control'
  category: string
  name: string
  description: string
  icon: string
  pluginId: string
  pluginRelease: string
  outputs: NodeOutput[]
  ports: string[]
  settings: ObjectSchema
  adminOnly: boolean
  externalProcessing: boolean
  externalMutation: boolean
  dataTransmitted: 'none' | 'metadata' | 'text' | 'file-content'
  retrySafety: 'safe' | 'keyed' | 'unsafe'
  workflowKind: string | null
  eventType: string | null
  latest: boolean
  workflowKinds: string[] | null
  aliases?: string[]
  keywords?: string[]
  groups?: SettingGroup[]
  surface?: 'inline' | 'expanded' | 'both'
  initialSettings?: Record<string, unknown> | null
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
  schemaVersion: 1
  kind: string
  trigger: { type: string, settings?: Record<string, unknown> }
  steps: StepDefinition[]
  edges: EdgeDefinition[]
  options?: Record<string, unknown>
}

export interface ValidationIssue {
  severity: 'error' | 'warning'
  code: string
  stepId: string | null
  path: string | null
  message: string
}

export interface StepShape {
  stepId: string
  ports: string[]
  outputs: NodeOutput[]
}

export interface WorkflowItem {
  id: string
  kind: string
  name: string
  enabled: boolean
  publishedRevision: number | null
  draftChanged: boolean
  triggerType: string | null
  createdAt: string
  updatedAt: string
  lastRun: { id: string, state: RunState, createdAt: string } | null
  recentFailures: number
}

export type TemplateResourceType = 'connection' | 'folder' | 'tag' | 'field'

export interface TemplateResource {
  key: string
  type: TemplateResourceType
  name: string
  fieldKey: string | null
  fieldType: string | null
  fieldOptions: string[] | null
  capability: string | null
  capabilityVersion: number | null
  features: string[] | null
}

export interface TemplateItem {
  id: string | null
  pluginId: string | null
  name: string
  description: string | null
  kind: string
  triggerType: string | null
  stepTypes: string[]
  available: boolean
  missing: string[]
  resources: TemplateResource[]
}

export interface WorkflowDetail {
  workflow: WorkflowItem
  draft: WorkflowDefinition
  published: WorkflowDefinition | null
  issues: ValidationIssue[]
  steps: StepShape[]
  layout: WorkflowLayout | null
}

export interface WorkflowLayout {
  positions?: Record<string, { x: number, y: number }>
}

export interface ValidationResponse {
  valid: boolean
  issues: ValidationIssue[]
  steps: StepShape[]
}

export interface RunItem {
  id: string
  workflowId: string
  revisionId: string
  state: RunState
  subjectFileId: string | null
  retryNumber: number
  cancelRequested: boolean
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  errorCode: string | null
  errorMessage: string | null
  historyDeleted: boolean
  test: boolean
  intake: boolean
  retryable: boolean
  subjectFileName?: string | null
  testExternalProcessing: boolean
  testExternalMutations: boolean
}

export type ReservationState = 'pending' | 'active' | 'quarantined' | 'discarded' | 'expired'

export interface ReservationItem {
  fileId: string
  state: ReservationState
  onFailure: string
  committedByStepId: string | null
  quarantinedAt: string | null
  expiresAt: string | null
}

export interface QuarantineItem {
  fileId: string
  runId: string
  workflowId: string
  workflowName: string
  name: string
  mimeType: string
  size: number
  errorCode: string | null
  errorMessage: string | null
  quarantinedAt: string | null
  expiresAt: string | null
  runRetryable: boolean
}

export interface StepItem {
  stepId: string
  nodeType: string
  state: StepState
  port: string | null
  attempts: number
  continuationReason: string | null
  resumeAt: string | null
  errorCode: string | null
  startedAt: string | null
  completedAt: string | null
  errorMessage: string | null
}

export interface HistoryItem {
  stepId: string
  retryNumber: number
  nodeType: string
  pluginRelease: string | null
  state: StepState
  port: string | null
  attempts: number
  settings: unknown
  outputs: unknown
  errorCode: string | null
  errorMessage: string | null
  log: string | null
  startedAt: string | null
  completedAt: string
}

export interface RunDetail {
  run: RunItem
  definition: WorkflowDefinition
  steps: StepItem[]
  history: HistoryItem[]
  reservation: ReservationItem | null
}

export const triggerId = 'trigger'
export const errorPort = 'error'

export const nodeCategories = ['triggers', 'logic', 'organize', 'content', 'data', 'share-and-notify', 'ai-and-text', 'flow'] as const

export const openRunStates: RunState[] = ['queued', 'running', 'retrying', 'waiting', 'needs_attention', 'canceling']

export const runStatus: Record<RunState, StatusStyle> = {
  queued: { color: 'neutral', icon: 'i-lucide-clock' },
  running: { color: 'info', icon: 'i-lucide-loader' },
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
  running: { color: 'info', icon: 'i-lucide-loader' },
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
  file: [
    ['id', 'string'], ['name', 'string'], ['originalName', 'string'], ['extension', 'string'], ['mimeType', 'string'], ['category', 'string'],
    ['size', 'number'], ['createdAt', 'date-time'], ['takenAt', 'date-time'], ['width', 'number'], ['height', 'number'],
    ['folder', 'folder'], ['tags', 'list'], ['attachments', 'list'], ['revision', 'number'],
  ],
  content: [
    ['id', 'string'], ['name', 'string'], ['extension', 'string'], ['mimeType', 'string'], ['category', 'string'], ['size', 'number'],
    ['sha256', 'string'], ['width', 'number'], ['height', 'number'], ['takenAt', 'date-time'], ['receivedAt', 'date-time'],
  ],
  folder: [['id', 'string'], ['name', 'string'], ['path', 'string']],
  tag: [['id', 'string'], ['name', 'string']],
  'attachment': [['id', 'string'], ['name', 'string'], ['kind', 'string'], ['size', 'number'], ['createdAt', 'date-time']],
  'working-attachment': [['id', 'string'], ['name', 'string'], ['kind', 'string'], ['size', 'number']],
}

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

export function isRefBinding(value: unknown): value is { ref: string } {
  return !!value && typeof value === 'object' && !Array.isArray(value) && typeof (value as { ref?: unknown }).ref === 'string' && Object.keys(value).length === 1
}

export function isTemplate(value: unknown): value is { template: string } {
  return !!value && typeof value === 'object' && !Array.isArray(value) && typeof (value as { template?: unknown }).template === 'string' && Object.keys(value).length === 1
}

export function compatible(want: ValueType, have: ValueType) {
  if (want === 'text') return have === 'string' || have === 'attachment' || have === 'working-attachment' || have === 'text' || have === 'any'
  return want === 'any' || have === 'any' || want === have
}

/** A list setting whose items are a single value rather than an object of fields. */
export function scalarItem(schema: SettingSchema): SettingSchema | null {
  const items = schema.items as ObjectSchema | undefined
  if (!items?.properties) return null
  const keys = Object.keys(items.properties)
  return keys.length === 1 && keys[0] === 'item' ? items.properties.item! : null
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

/** Left-to-right layered positions. */
export function layoutGraph(graph: WorkflowGraph, size = { width: 240, height: 72, gapX: 100, gapY: 36 }) {
  const layers = graph.layers()
  const columns = new Map<number, string[]>()
  for (const id of graph.ordered()) {
    const layer = layers.get(id)!
    columns.set(layer, [...(columns.get(layer) ?? []), id])
  }
  const tallest = Math.max(1, ...[...columns.values()].map(c => c.length))
  const positions = new Map<string, { x: number, y: number }>()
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
  title?: string | null
  description?: string | null
  children?: ValueChoice[]
}

function expand(path: string, type: ValueType, source: string, label: string, mayBeMissing: boolean, depth = 0): ValueChoice {
  const fields = depth < 2 ? valueFields[type] : undefined
  return {
    path,
    type,
    source,
    label,
    mayBeMissing,
    children: fields?.map(([name, fieldType]) => expand(`${path}.${name}`, fieldType, source, name, mayBeMissing, depth + 1)),
  }
}

/** Values a step can read: its ancestors' outputs, the subject, the run and the owner. Nearest sources come first. */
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
  const result: ValueChoice[] = [subject]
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

export function filterChoices(choices: ValueChoice[], want: ValueType): ValueChoice[] {
  const result: ValueChoice[] = []
  for (const choice of choices) {
    const children = choice.children ? filterChoices(choice.children, want) : undefined
    const fits = compatible(want, choice.type)
    if (fits || children?.length) result.push({ ...choice, children: children?.length ? children : undefined })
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

/** The nearest compatible value for a required input: a target gets the subject, others the closest exact-type output. */
export function suggestValue(choices: ValueChoice[], want: ValueType): string | null {
  if (want === 'any') return null
  if (want === 'file') return 'subject'
  if (want === 'text') {
    const text = choices.find(c => (c.type === 'attachment' || c.type === 'working-attachment') && c.source !== 'subject' && !c.mayBeMissing)
    return text?.path ?? null
  }
  const exact = choices.find(c => c.source !== 'subject' && c.source !== 'run' && c.source !== 'owner' && c.type === want && !c.mayBeMissing)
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

export function isVisible(schema: SettingSchema, settings: Record<string, unknown>, properties?: Record<string, SettingSchema>) {
  const when = schema['x-visible-when']
  return !when || current(settings, properties, when.setting) === JSON.stringify(when.equals ?? null)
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
