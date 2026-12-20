import type { CapabilityNeed, NodeItem, NodeOutput, SettingSchema, ValueType } from './workflow'
import { capabilityOptions, choiceFits } from './workflow'

export interface PickerContext {
	kind: 'step' | 'trigger'
	workflowKind: string
	isAdmin: boolean
	sourceOutputs: NodeOutput[]
	/** The id of the step the new one is added after, such as `avenvail.transcription.transcribe`. */
	sourceNode?: string
	/** The port of the source step the new one follows, such as `next` or `no-speech`. */
	sourcePort?: string
}

export type Unavailable = { reason: 'workflow-kind', kinds: string[] } | { reason: 'admin-only' }

/** A connection setting, satisfied by a connection with any one of its options. */
export interface ConnectionNeed {
	options: CapabilityNeed[]
	/** Left empty, the step uses an instance connection, such as the transcription default. */
	optional: boolean
}

/** `unknown` until the connections have loaded, or for an optional connection whose instance default can't be checked. */
export type ConnectionStatus = 'unknown' | 'missing' | 'ready'

export interface InstanceConnection {
	key: string
	offers: string[][]
	/** The service each instance connection was set up as, in the order of `offers`. */
	services?: { typeId: string, presetId: string | null }[]
}

/**
 * Whether the person can run a step needing a connection: one of theirs fits, or the connection is optional and an instance
 * connection the server says their workflows may use offers what the step needs.
 */
export function connectionStatus(need: ConnectionNeed, own: ((o: CapabilityNeed) => boolean) | null, instance: InstanceConnection[] | null): ConnectionStatus {
	if (!own) return 'unknown'
	if (need.options.some(own)) return 'ready'
	if (!need.optional) return 'missing'
	if (!instance) return 'unknown'
	const offers = need.options.map(o => instance.find(i => i.key === `${o.capability}@${o.version}`)?.offers)
	if (need.options.some((o, i) => offers[i]?.some(features => o.features.every(f => features.includes(f))))) return 'ready'
	return offers.some(o => !o) ? 'unknown' : 'missing'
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
	needs: PickerNeed[]
	/** Names of the integrations that can serve the step's connections, for search. */
	integrationNames: string[]
	reason: string
	firstParty: boolean
}

export interface PickerNeed {
	name: string
	status: ConnectionStatus
	/** Keys of the integrations (connection services) that can serve the connection, such as `avenvail.ai.anthropic:anthropic`. */
	integrations: string[]
	/** Keys of the integrations through which the person's own connections or an instance default already serve it. */
	readyVia: string[]
}

export type AvailabilityFilter = 'all' | 'ready' | 'setup'

export interface NodePickerFilters {
	availability: AvailabilityFilter
	integrations: string[]
}

export function anyFilters(filters: NodePickerFilters) {
	return filters.availability !== 'all' || filters.integrations.length > 0
}

export const noFilters: NodePickerFilters = { availability: 'all', integrations: [] }

/**
 * A connection's status once integrations are chosen: a connection one of them can serve is only ready when one of them
 * serves it, so a configured alternative doesn't count.
 */
export function needStatus(need: PickerNeed, integrations: string[]): ConnectionStatus {
	if (!integrations.length || !need.integrations.some(i => integrations.includes(i))) return need.status
	if (need.readyVia.some(i => integrations.includes(i))) return 'ready'
	return need.status === 'unknown' ? 'unknown' : 'missing'
}

/** Whether a step can be used now: nothing restricts it and every connection it needs is ready. */
export function isReady(entry: PickerEntry, integrations: string[] = []) {
	return !entry.unavailable && entry.needs.every(n => needStatus(n, integrations) === 'ready')
}

/** Whether a step needs a connection the person hasn't set up. Unknown connections and restricted steps don't count. */
export function needsSetup(entry: PickerEntry, integrations: string[] = []) {
	return !entry.unavailable && entry.needs.some(n => needStatus(n, integrations) === 'missing')
}

export function supportsAny(entry: PickerEntry, integrations: string[]) {
	return entry.needs.some(n => n.integrations.some(i => integrations.includes(i)))
}

/** Integrations are OR'd with each other and AND'd with availability. */
export function matchesFilters(entry: PickerEntry, filters: NodePickerFilters) {
	if (filters.integrations.length && !supportsAny(entry, filters.integrations)) return false
	if (filters.availability === 'ready') return isReady(entry, filters.integrations)
	if (filters.availability === 'setup') return needsSetup(entry, filters.integrations)
	return true
}

/** A service a connection is made from, as the picker needs it to match steps. */
export interface IntegrationService {
	key: string
	typeId: string
	presetId: string | null
	/** The capability keys it can offer, such as `ai.chat@1`. */
	capabilities: string[]
	/** The features its type can offer, by capability key. */
	features: Record<string, string[]>
}

/** Services whose connections can fill one of the need's options, feature for feature. */
export function needIntegrations(need: ConnectionNeed, services: IntegrationService[]) {
	return services.filter(s => need.options.some((o) => {
		const key = `${o.capability}@${o.version}`
		return s.capabilities.includes(key) && o.features.every(f => s.features[key]?.includes(f))
	})).map(s => s.key)
}

/** Compares names the way people read lists: by locale, ignoring case, with numbers in numeric order. */
export function nameCollator(locale: string) {
	return new Intl.Collator(locale, { sensitivity: 'base', numeric: true })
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
	const required = node.settings.required ?? []
	return Object.entries(node.settings.properties ?? {})
		.filter(([, s]: [string, SettingSchema]) => s['x-type'] === 'connection' && s['x-capability'])
		.map(([key, s]) => ({ options: capabilityOptions(s), optional: !required.includes(key) }))
}

const genericTypes: ValueType[] = ['any', 'string', 'number', 'boolean', 'object', 'list', 'file']

/** Whether the node has a setting that takes a specific value the source step produces, such as content or text. */
export function consumes(node: NodeItem, outputs: NodeOutput[]) {
	const specific = outputs.filter(o => !genericTypes.includes(o.type))
	if (!specific.length) return false
	return Object.values(node.settings.properties ?? {}).some(s => s['x-bindable'] && !genericTypes.includes(s['x-type'])
		&& specific.some(o => choiceFits(s['x-type'], s['x-accepts'], o)))
}

function phraseScore(text: string, query: string, exact: number) {
	const value = normalizeText(text)
	if (!value) return 0
	if (value === query) return exact
	if (value.startsWith(query)) return exact - 100
	if (textWords(value).some(w => w.startsWith(query))) return exact - 200
	if (value.includes(query)) return exact - 300
	return 0
}

/**
 * Ranks entries for a query: exact name, then name prefix and word matches, then aliases, descriptions, categories
 * and keywords. Every word of the query has to match somewhere, but words matched apart rank below an exact alias, so a
 * step's old name finds that step first. Unavailable entries sort after available ones.
 */
export function searchEntries(entries: PickerEntry[], rawQuery: string, boost?: (entry: PickerEntry) => boolean) {
	const query = normalizeText(rawQuery)
	if (!query) return entries
	const tokens = textWords(query)
	const scored: { entry: PickerEntry, score: number }[] = []
	for (const entry of entries) {
		const fields = [
			{ text: entry.name, weight: 1000 },
			...entry.aliases.map(text => ({ text, weight: 650 })),
			{ text: entry.description, weight: 400 },
			{ text: entry.categoryLabel, weight: 350 },
			...entry.integrationNames.map(text => ({ text, weight: 380 })),
			...entry.keywords.map(text => ({ text, weight: 300 })),
		]
		let score = Math.max(0, ...fields.map(f => phraseScore(f.text, query, f.weight)))
		if (!score && tokens.length > 1) {
			const all = fields.flatMap(f => textWords(f.text).map(w => ({ w, weight: f.weight })))
			const hits = tokens.map(token => Math.max(0, ...all.filter(x => x.w.startsWith(token)).map(x => x.weight)))
			if (hits.every(h => h > 0)) score = Math.min(580, Math.min(...hits) - 350)
		}
		if (score <= 0) continue
		if (boost?.(entry)) score += 50
		if (entry.unavailable) score -= 2000
		scored.push({ entry, score })
	}
	return scored.sort((a, b) => b.score - a.score || a.entry.name.localeCompare(b.entry.name)).map(s => s.entry)
}
