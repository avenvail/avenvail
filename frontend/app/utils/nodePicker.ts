import type { CapabilityNeed, NodeItem, NodeOutput, SettingSchema, ValueType } from './workflow'
import { capabilityOptions } from './workflow'

export interface PickerContext {
  kind: 'step' | 'trigger'
  workflowKind: string
  isAdmin: boolean
  sourceOutputs: NodeOutput[]
}

export type Unavailable = { reason: 'workflow-kind', kinds: string[] } | { reason: 'admin-only' }

/** A connection setting, satisfied by a connection with any one of its options. */
export interface ConnectionNeed {
  options: CapabilityNeed[]
}

export interface PickerEntry {
  node: NodeItem
  name: string
  description: string
  category: string
  categoryLabel: string
  aliases: string[]
  keywords: string[]
  unavailable: Unavailable | null
  connections: ConnectionNeed[]
  needs: { name: string, missing: boolean }[]
  reason: string
  firstParty: boolean
}

export function isFirstParty(pluginId: string) {
  return pluginId === 'avenvail' || pluginId.startsWith('avenvail.')
}

export function pickerNodes(nodes: NodeItem[], kind: PickerContext['kind']) {
  return nodes.filter(n => n.latest && (kind === 'trigger' ? n.kind === 'trigger' : n.kind !== 'trigger'))
}

/** Mirrors the server's workflow-kind and admin checks, so a step the validator would reject can't be added. */
export function unavailability(node: NodeItem, ctx: Pick<PickerContext, 'workflowKind' | 'isAdmin'>): Unavailable | null {
  const kinds = node.kind === 'trigger' ? (node.workflowKind ? [node.workflowKind] : null) : node.workflowKinds
  if (kinds && !kinds.includes(ctx.workflowKind)) return { reason: 'workflow-kind', kinds }
  if (node.adminOnly && !ctx.isAdmin) return { reason: 'admin-only' }
  return null
}

export function connectionNeeds(node: NodeItem): ConnectionNeed[] {
  return Object.values(node.settings.properties ?? {})
    .filter((s: SettingSchema) => s['x-type'] === 'connection' && s['x-capability'])
    .map(s => ({ options: capabilityOptions(s) }))
}

/** Mirrors WorkflowValidator.Compatible on the server. */
export function valueFits(setting: ValueType, value: ValueType) {
  return setting === 'any' || value === 'any' || setting === value
    || (setting === 'text' && ['string', 'attachment', 'working-attachment'].includes(value))
}

const genericTypes: ValueType[] = ['any', 'string', 'number', 'boolean', 'object', 'list', 'file']

/** Whether the node has a setting that takes a specific value the source step produces, such as content or text. */
export function consumes(node: NodeItem, outputs: NodeOutput[]) {
  const specific = outputs.filter(o => !genericTypes.includes(o.type))
  if (!specific.length) return false
  return Object.values(node.settings.properties ?? {}).some(s => s['x-bindable'] && !genericTypes.includes(s['x-type']) && specific.some(o => valueFits(s['x-type'], o.type)))
}

function normalize(text: string) {
  return text.toLocaleLowerCase().normalize('NFKD').replace(/[̀-ͯ]/g, '').replace(/\s+/g, ' ').trim()
}

function words(text: string) {
  return normalize(text).split(/[^\p{L}\p{N}]+/u).filter(Boolean)
}

function phraseScore(text: string, query: string, exact: number) {
  const value = normalize(text)
  if (!value) return 0
  if (value === query) return exact
  if (value.startsWith(query)) return exact - 100
  if (words(value).some(w => w.startsWith(query))) return exact - 200
  if (value.includes(query)) return exact - 300
  return 0
}

/**
 * Ranks entries for a query: exact name, then name prefix and word matches, then aliases, descriptions, categories
 * and keywords. Every word of the query has to match somewhere. Unavailable entries sort after available ones.
 */
export function searchEntries(entries: PickerEntry[], rawQuery: string, boost?: (entry: PickerEntry) => boolean) {
  const query = normalize(rawQuery)
  if (!query) return entries
  const tokens = words(query)
  const scored: { entry: PickerEntry, score: number }[] = []
  for (const entry of entries) {
    const fields = [
      { text: entry.name, weight: 1000 },
      ...entry.aliases.map(text => ({ text, weight: 650 })),
      { text: entry.description, weight: 400 },
      { text: entry.categoryLabel, weight: 350 },
      ...entry.keywords.map(text => ({ text, weight: 300 })),
    ]
    let score = Math.max(0, ...fields.map(f => phraseScore(f.text, query, f.weight)))
    if (!score && tokens.length > 1) {
      const all = fields.flatMap(f => words(f.text).map(w => ({ w, weight: f.weight })))
      const hits = tokens.map(token => Math.max(0, ...all.filter(x => x.w.startsWith(token)).map(x => x.weight)))
      if (hits.every(h => h > 0)) score = Math.min(...hits) - 350
    }
    if (score <= 0) continue
    if (boost?.(entry)) score += 50
    if (entry.unavailable) score -= 2000
    scored.push({ entry, score })
  }
  return scored.sort((a, b) => b.score - a.score || a.entry.name.localeCompare(b.entry.name)).map(s => s.entry)
}
