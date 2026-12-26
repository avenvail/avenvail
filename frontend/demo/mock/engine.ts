import type * as Api from '~/api/generated'
import { fromDate, parseDate, parseDateTime, parseDuration, toCalendarDate } from '@internationalized/date'
import type { DemoFile, DemoStore, EventOrigin } from './store'
import { addTag, setField } from './library'
import { attachmentsOf, emailValues, mimeMatches } from './mailbox'
import { fold, typeOf, words } from './search'
import { simulatedInDemo } from '~/utils/demo'
import type { ObjectSchema } from '~/utils/workflow'
import { defaultHistory, isRefBinding, startsFromEmail } from '~/utils/workflow'
import { textOf } from './documents'
import { imageDescriptions } from './samples'
import { hasTranscript, sampleRecording, transcriptText } from './transcripts'
import { randomCode, touch } from './views'
import { compareWorkflowDates, simulatedWait, workflowDate } from './workflowDates'

// A small in-browser workflow runner for the demo. Library steps (conditions, rename, move, tags, fields...) really
// run against the demo library. Steps that would reach an AI model, OCR engine or another service never do: they
// return sample outputs, and their history says so.

export interface StepDef { id: string, type: string, settings?: Record<string, unknown>, onError?: string, name?: string }
export interface Definition { schemaVersion: number, kind: string, trigger: Omit<StepDef, 'id'>, steps: StepDef[], edges: { from: string, port?: string, to: string }[], options?: Record<string, unknown> }

export function definitionZones(definition: Definition, me: Api.Me) {
	const fallback: Api.ZoneItem = { id: 'UTC', source: 'fallback' }
	const zone = (id: unknown, source: Api.ZoneItem['source'], inherited: Api.ZoneItem): Api.ZoneItem =>
		typeof id === 'string' && id ? { id, source } : inherited
	const server = me.defaultTimeZone === 'UTC' ? fallback : zone(me.defaultTimeZone, 'server', fallback)
	const account = zone(me.timeZone, 'account', server)
	const legacy = definition.schemaVersion === 1
	const timeZone = zone(definition.options?.timeZone, 'workflow', legacy ? fallback : account)
	const schedule = definition.trigger.type.startsWith('avenvail.core.schedule@')
	return {
		timeZone,
		scheduleTimeZone: schedule ? zone(definition.trigger.settings?.timeZone, 'schedule', legacy ? fallback : timeZone) : null,
	}
}

export const simulatedLog = 'Simulated in the demo: this step didn\'t really run, and nothing was sent to an outside service. The outputs are samples of what the step returns.'
const placeholderLog = 'The outputs are placeholders.'

type Values = Record<string, unknown>

class StepError extends Error {
	constructor(readonly code: string, message: string) {
		super(message)
	}
}

export function nodeOf(store: DemoStore, type: string) {
	return store.catalog.nodes.find(n => n.type === type) ?? null
}

export const isSimulated = simulatedInDemo

// Values and templates ----------------------------------------------------------------------------------------------

function lookup(values: Values, path: string): { found: boolean, value: unknown } {
	let current: unknown = values
	for (const segment of path.split('.')) {
		if (current && typeof current === 'object' && segment in (current as Record<string, unknown>)) current = (current as Record<string, unknown>)[segment]
		else return { found: false, value: undefined }
	}
	return { found: true, value: current }
}

export function text(value: unknown): string {
	if (value === null || value === undefined) return ''
	if (typeof value === 'string') return value
	if (typeof value === 'number' || typeof value === 'boolean') return String(value)
	if (Array.isArray(value)) return value.map(text).join(', ')
	if (typeof value === 'object' && typeof (value as { name?: unknown }).name === 'string') return (value as { name: string }).name
	return JSON.stringify(value)
}

/** Moves a date like the server's `add` filter: a date stays a date, a date and time keeps its offset or lack of one. */
export function addToDate(value: string, n: number, unit: string) {
	value = value.trim()
	if (value === '') return ''
	const zone = /(?:Z|[+-]\d{2}:\d{2})$/.exec(value)?.[0]
	const local = zone ? value.slice(0, -zone.length) : value
	if (!Number.isInteger(n) || Math.abs(n) > 10000 || !['days', 'weeks', 'months', 'years'].includes(unit)) {
		throw new StepError('template_invalid', '\'add\' takes a whole number and days, weeks, months or years.')
	}
	const amount = { [unit]: n }
	try {
		if (local.length === 10 && !zone) return parseDate(local).add(amount).toString()
		const moved = parseDateTime(local).add(amount).set({ millisecond: 0 }).toString()
		return zone === undefined ? moved : moved + (zone === 'Z' ? '+00:00' : zone)
	}
	catch {
		throw new StepError('template_value_invalid', `'${value}' isn't a date.`)
	}
}

function legacyDate(iso: string, timeZone: string) {
	const dateOnly = /^\d{4}-\d{2}-\d{2}$/.test(iso)
	const instant = new Date(dateOnly || /(?:Z|[+-]\d\d:\d\d)$/i.test(iso) ? iso : iso + 'Z')
	if (!Number.isNaN(instant.getTime())) return fromDate(instant, dateOnly ? 'UTC' : timeZone)
}

/** Formats a date with the .NET custom format letters the server uses (yyyy, MM, dddd, dd, HH, mm, ss). */
export function formatDate(iso: string, format: string, timeZone = 'UTC', version = 1) {
	if (iso === '') return ''
	const d = version === 1 ? legacyDate(iso, timeZone) : workflowDate(iso, timeZone) ?? legacyDate(iso, timeZone)
	if (!d) throw new StepError('template_value_invalid', `'${iso}' isn't a date.`)
	const pad = (n: number, w = 2) => String(n).padStart(w, '0')
	const months = ['January', 'February', 'March', 'April', 'May', 'June', 'July', 'August', 'September', 'October', 'November', 'December']
	const weekday = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'][new Date(Date.UTC(d.year, d.month - 1, d.day)).getUTCDay()]!
	const tokens: Record<string, string> = {
		yyyy: String(d.year),
		yy: pad(d.year % 100),
		MMMM: months[d.month - 1]!,
		MMM: months[d.month - 1]!.slice(0, 3),
		MM: pad(d.month),
		M: String(d.month),
		dddd: weekday,
		ddd: weekday.slice(0, 3),
		dd: pad(d.day),
		d: String(d.day),
		HH: pad(d.hour),
		H: String(d.hour),
		mm: pad(d.minute),
		ss: pad(d.second),
	}
	return format.replace(/'([^']*)'|yyyy|yy|MMMM|MMM|MM|M|dddd|ddd|dd|d|HH|H|mm|ss/g, (match, quoted: string | undefined) => quoted ?? tokens[match] ?? match)
}

function slug(s: string) {
	return fold(s).replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
}

function size(bytes: number) {
	const units = ['B', 'KB', 'MB', 'GB', 'TB']
	let i = 0
	while (bytes >= 1024 && i < units.length - 1) {
		bytes /= 1024
		i++
	}
	return i === 0 ? `${Math.round(bytes)} B` : `${Math.round(bytes * 10) / 10} ${units[i]}`
}

export function render(template: string, values: Values, timeZone = 'UTC', version = 1) {
	return template.replace(/\{\{([^}]*)\}\}/g, (_, expression: string) => {
		const [path, ...filters] = expression.split('|').map(p => p.trim())
		let { found, value } = lookup(values, path!)
		let lenient = false
		for (const filter of filters) {
			const colon = filter.indexOf(':')
			const name = (colon < 0 ? filter : filter.slice(0, colon)).trim()
			const args = colon < 0 ? [] : [...filter.slice(colon + 1).matchAll(/'([^']*)'|"([^"]*)"|(-?\d+)/g)].map(m => m[1] ?? m[2] ?? m[3]!)
			if (name === 'default' || name === 'optional') {
				if (!found || value === null || value === undefined) {
					value = name === 'default' ? (args[0] ?? '') : ''
					found = true
				}
				lenient = true
				continue
			}
			if (!found || value === null || value === undefined) break
			if (name === 'json') {
				value = JSON.stringify(value)
				continue
			}
			const s = text(value)
			switch (name) {
				case 'lower': value = s.toLowerCase(); break
				case 'upper': value = s.toUpperCase(); break
				case 'slug': value = slug(s); break
				case 'truncate': value = s.slice(0, Number(args[0] ?? s.length)); break
				case 'replace': value = args[0] ? s.split(args[0]).join(args[1] ?? '') : s; break
				case 'date': value = formatDate(s, args[0] ?? 'yyyy-MM-dd', timeZone, version); break
				case 'add': value = addToDate(s, args.length < 1 || args.length > 2 ? Number.NaN : Number(args[0]), args[1] ?? 'days'); break
				case 'size': value = typeof value === 'number' ? size(value) : s; break
				case 'join': value = Array.isArray(value) ? value.map(text).join(args[0] ?? ', ') : s; break
				default: value = s
			}
		}
		if (!found || value === null || value === undefined) {
			if (lenient) return ''
			throw new StepError('input_missing', `The template needs '${path}', which has no value in this run. Add '| default' or '| optional' to allow that.`)
		}
		return text(value)
	})
}

type Schema = Partial<Pick<ObjectSchema, 'properties' | 'required'>> & { items?: unknown }

/**
 * Resolves a step's settings: `{ ref }` reads a value, `{ template }` renders text, anything else is literal. Like the
 * server, a setting the schema doesn't require is left out when its value is missing, or is null and the setting can't be.
 */
export function resolve(setting: unknown, values: Values, timeZone = 'UTC', version = 1, schema?: Schema): unknown {
	if (Array.isArray(setting)) return setting.map(item => resolve(item, values, timeZone, version, schema?.items as Schema | undefined))
	if (setting && typeof setting === 'object') {
		const o = setting as Record<string, unknown>
		const keys = Object.keys(o)
		if (keys.length === 1 && typeof o.ref === 'string') {
			const { found, value } = lookup(values, o.ref)
			if (!found) throw new StepError('input_missing', `'${o.ref}' has no value in this run.`)
			return value
		}
		if (keys.length === 1 && typeof o.template === 'string') return render(o.template, values, timeZone, version)
		const kept = (key: string, value: unknown) => {
			const spec = schema?.properties?.[key]
			if (!spec || schema.required?.includes(key) || !isRefBinding(value)) return true
			const target = lookup(values, value.ref)
			return target.found && (target.value !== null || !!spec['x-nullable'])
		}
		return Object.fromEntries(Object.entries(o)
			.filter(([k, v]) => kept(k, v))
			.map(([k, v]) => [k, resolve(v, values, timeZone, version, schema?.properties?.[k])]))
	}
	return setting
}

// The library as workflows see it -----------------------------------------------------------------------------------

function folderPath(store: DemoStore, id: string): string {
	const folder = store.state.folders.find(f => f.id === id)
	if (!folder) return ''
	return folder.parentId ? `${folderPath(store, folder.parentId)}/${folder.name}` : folder.name
}

export function fileValue(store: DemoStore, file: DemoFile) {
	const d = file.detail
	const folder = d.folderId ? store.state.folders.find(f => f.id === d.folderId) : null
	return {
		type: 'file',
		id: d.id,
		name: d.name,
		originalName: d.originalName,
		extension: d.name.includes('.') ? d.name.slice(d.name.lastIndexOf('.')) : '',
		mimeType: d.mimeType,
		category: typeOf(d.mimeType),
		size: d.size,
		createdAt: d.createdAt,
		takenAt: d.takenAt,
		width: d.width,
		height: d.height,
		folder: folder ? { id: folder.id, name: folder.name, path: folderPath(store, folder.id) } : null,
		tags: d.tags.map(t => ({ id: t.id, name: t.name })),
		revision: d.revision,
		fields: Object.fromEntries(d.fields.map(f => [f.key, f.value])),
		attachments: d.attachments.map(a => ({ id: a.id, name: a.name, kind: a.kind, size: a.size, createdAt: a.createdAt })),
		...(file.email ? { email: file.email } : {}),
	}
}

// Rules -------------------------------------------------------------------------------------------------------------

type DemoRule = { value?: unknown, operator?: string, operand?: unknown, caseSensitive?: boolean }

const unary = ['exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty']

/** Evaluates a rule the way the backend's Rules.Evaluate does, with the reason a comparison couldn't be made. */
export function ruleResult(rule: DemoRule, calendarZone?: string): { met: boolean, reason?: string } {
	const a = rule.value
	const b = rule.operand
	const fix = (v: unknown) => rule.caseSensitive ? key(v) : key(v).toLowerCase()
	const empty = (v: unknown) => v === '' || (Array.isArray(v) && !v.length)
	switch (rule.operator) {
		case 'exists': return { met: a !== undefined }
		case 'not-exists': return { met: a === undefined }
		case 'is-null': return { met: a === null }
		case 'is-not-null': return { met: a !== undefined && a !== null }
		case 'is-empty': return { met: empty(a) }
		case 'is-not-empty': return { met: a !== undefined && a !== null && !empty(a) }
	}
	if (!rule.operator || unary.includes(rule.operator)) return { met: false }
	if (a === undefined) return { met: false, reason: 'missing' }
	if (a === null) return { met: false, reason: 'null' }
	if (b === undefined || b === null) return { met: false, reason: 'no-operand' }
	const dates = calendarZone ? compareWorkflowDates(a, b, calendarZone) : undefined
	const equal = (x: unknown, y: unknown) => {
		if (typeof x === 'number' && typeof y === 'number') return x === y
		if (typeof x === 'boolean' || typeof y === 'boolean') return x === y
		return fix(x) === fix(y)
	}
	const contains = () => Array.isArray(a) ? a.some(i => equal(i, b) || (i !== null && typeof i === 'object' && !Array.isArray(i) && fix(text(i)) === fix(text(b)))) : fix(text(a)).includes(fix(text(b)))
	switch (rule.operator) {
		case 'equals': return { met: dates === undefined ? equal(a, b) : dates === 0 }
		case 'not-equals': return { met: dates === undefined ? !equal(a, b) : dates !== 0 }
		case 'contains': return { met: contains() }
		case 'not-contains': return { met: !contains() }
		case 'starts-with': return { met: fix(text(a)).startsWith(fix(text(b))) }
		case 'ends-with': return { met: fix(text(a)).endsWith(fix(text(b))) }
		case 'matches': try {
			return { met: new RegExp(text(b), rule.caseSensitive ? '' : 'i').test(text(a)) }
		}
		catch {
			return { met: false }
		}
	}
	const c = dates ?? compare(a, b)
	if (c === undefined) return { met: false, reason: 'incomparable' }
	return { met: rule.operator === 'gt' ? c > 0 : rule.operator === 'gte' ? c >= 0 : rule.operator === 'lt' ? c < 0 : c <= 0 }
}

export function evaluateRule(rule: DemoRule, calendarZone?: string): boolean {
	return ruleResult(rule, calendarZone).met
}

/** Resources compare by id, other values by their text. */
function key(v: unknown) {
	if (v === null) return 'null'
	return v && typeof v === 'object' && !Array.isArray(v) && 'id' in v ? String((v as { id: unknown }).id) : text(v)
}

/** Numbers compare as numbers and two dates as dates; anything else can't be compared. */
function compare(x: unknown, y: unknown) {
	if (typeof x === 'number' && typeof y === 'number') return x - y
	if (typeof x === 'string' && typeof y === 'string') {
		const dx = Date.parse(x)
		const dy = Date.parse(y)
		if (!Number.isNaN(dx) && !Number.isNaN(dy)) return dx - dy
	}
	return undefined
}

// Sample outputs for simulated steps --------------------------------------------------------------------------------

function sourceText(file: DemoFile | null, settings: Record<string, unknown>) {
	const given = typeof settings.text === 'string' ? settings.text : ''
	return [given, (file ? textOf(file) : null) ?? '', file?.detail.name ?? '', ...(file?.detail.tags.map(t => t.name) ?? [])].join('\n')
}

function aiDetails(store: DemoStore, settings: Record<string, unknown>) {
	const connection = store.state.connections.find(c => c.id === (settings.connection as { id?: string } | undefined)?.id)
	const model = (settings.model as string | undefined) ?? (connection?.settings as { defaultModel?: string } | undefined)?.defaultModel ?? 'sample-model'
	return { simulated: true, connection: connection?.name ?? null, model, inputTokens: 0, outputTokens: 0 }
}

const stop = new Set(['the', 'and', 'for', 'with', 'this', 'that', 'from', 'your', 'into', 'have', 'will', 'there', 'their', 'what', 'about', 'png', 'jpg', 'pdf', 'screenshot'])

function keywords(source: string, count: number) {
	const tally = new Map<string, number>()
	for (const w of words(source)) {
		if (w.length < 4 || stop.has(w) || /^\d+$/.test(w)) continue
		tally.set(w, (tally.get(w) ?? 0) + 1)
	}
	return [...tally.entries()].sort((a, b) => b[1] - a[1]).slice(0, count).map(([w]) => w)
}

function extractValue(source: string, type: string, key: string) {
	const lines = source.split('\n').map(l => l.trim()).filter(Boolean)
	if (type === 'date') {
		const iso = /\b(\d{4})-(\d{2})-(\d{2})\b/.exec(source.replace(/^Sent on: .*$/m, ''))
		if (iso) return iso[0]
		const us = /\b(\d{1,2})\/(\d{1,2})\/(\d{4})\b/.exec(source)
		return us ? `${us[3]}-${us[1]!.padStart(2, '0')}-${us[2]!.padStart(2, '0')}` : null
	}
	if (type === 'number' || type === 'integer') {
		const total = /total[^\d$]*\$?\s*(\d+(?:\.\d+)?)/i.exec(source)
		const any = /\$?\s*(\d+(?:\.\d+)?)/.exec(source)
		const value = Number((total ?? any)?.[1])
		return Number.isNaN(value) ? null : value
	}
	if (type === 'boolean') return null
	if (key === 'time') return /\b([01]\d|2[0-3]):[0-5]\d\b/.exec(source)?.[0] ?? null
	const labeled = lines.find(l => fold(l).startsWith(`${fold(key === 'what' ? 'subject' : key)}: `))
	if (labeled) return labeled.slice(labeled.indexOf(':') + 1).trim()
	if (/merchant|store|vendor|company|title|name/i.test(key)) {
		const first = lines[0]
		return first ? first.replace(/\b([A-Z])([A-Z]+)\b/g, (_, a: string, b: string) => a + b.toLowerCase()) : null
	}
	return lines.find(l => fold(l).includes(fold(key))) ?? lines[0] ?? null
}

function sampleOutputs(store: DemoStore, node: Api.NodeItem, settings: Record<string, unknown>, file: DemoFile | null): { port: string, outputs: Record<string, unknown> } {
	const source = sourceText(file, settings)
	const ai = aiDetails(store, settings)
	switch (node.id) {
		case 'avenvail.ai.detect': {
			const question = typeof settings.question === 'string' ? settings.question : ''
			const asked = keywords(question, 6)
			const yes = asked.some(w => words(source).some(s => s.startsWith(w.slice(0, 5))))
			return { port: yes ? 'yes' : 'no', outputs: { answer: yes ? 'yes' : 'no', confidence: 0.9, probability: yes ? 0.92 : 0.08, reason: yes ? 'The file looks like what the question describes.' : 'Nothing in the file matches the question.', ai } }
		}
		case 'avenvail.ai.extract': {
			const fields = (settings.fields as { key: string, type?: string }[] | undefined) ?? []
			const outputs: Record<string, unknown> = { missing: [], confidence: {}, ai }
			for (const field of fields) {
				const value = extractValue((file ? textOf(file) : null) ?? source, field.type ?? 'text', field.key)
				outputs[field.key] = value
				if (value === null) (outputs.missing as string[]).push(field.key)
			}
			return { port: 'next', outputs }
		}
		case 'avenvail.ai.classify': {
			const categories = (settings.categories as { id?: string, key?: string, label?: string, name?: string }[] | undefined) ?? []
			const have = words(source)
			const pick = categories.find(c => words(`${c.id ?? c.key ?? ''} ${c.label ?? c.name ?? ''}`).some(w => w.length >= 4 && have.some(h => h.startsWith(w.slice(0, 5))))) ?? categories[0]
			const key = pick?.id ?? pick?.key ?? pick?.label ?? 'other'
			return { port: 'next', outputs: { category: key, label: pick?.label ?? key, matched: !!pick, confidence: 0.8, probabilities: Object.fromEntries(categories.map(c => [c.id ?? c.key ?? c.label, c === pick ? 0.8 : 0.2 / Math.max(1, categories.length - 1)])), reason: 'Sample classification from the file name and text.', ai } }
		}
		case 'avenvail.ai.suggest-tags': {
			const names = keywords(source, Number(settings.maxTags ?? 3) || 3)
			return { port: 'next', outputs: { tags: names.map(name => ({ name })), tagNames: names, newTags: names, matched: names.length > 0, probabilities: Object.fromEntries(names.map(n => [n, 0.8])), ai } }
		}
		case 'avenvail.ai.describe-image': {
			const canned = file ? imageDescriptions[file.detail.name] : undefined
			const firstLine = (file ? textOf(file) : null)?.split('\n').map(l => l.trim()).find(Boolean)
			const subject = file ? file.detail.name.replace(/\.[^.]+$/, '') : 'the image'
			return { port: 'next', outputs: { description: canned ?? (firstLine ? `An image with the text "${firstLine}".` : `An image titled ${subject}.`), ai } }
		}
		case 'avenvail.ai.summarize': {
			const body = ((file ? textOf(file) : null) ?? source).replace(/\s+/g, ' ').trim()
			return { port: 'next', outputs: { summary: body.length > 220 ? `${body.slice(0, 217)}...` : body, ai } }
		}
		case 'avenvail.ai.generate-text':
			return { port: 'next', outputs: { text: file?.detail.name === sampleRecording.name ? sampleRecording.notes : `Sample text for "${file?.detail.name ?? 'this run'}". In a real run your AI model writes this.`, ai } }
		case 'avenvail.transcription.transcribe': {
			const saved = file ? transcriptText(file) : null
			const text = saved ?? `Sample transcript of ${file?.detail.name ?? 'the recording'}. In a real run your transcription connection writes what was said.`
			const seconds = file?.detail.media?.durationMs != null ? file.detail.media.durationMs / 1000 : null
			return { port: 'next', outputs: { text, segments: null, language: 'en', outputLanguage: 'en', duration: seconds, segmentCount: saved ? sampleRecording.segments.length : 1, characters: text.length, reused: saved !== null } }
		}
		case 'avenvail.ocr.extract-text': {
			const found = (file ? textOf(file) : null)?.trim() ?? ''
			const ocr = { simulated: true, engine: 'sample' }
			return found
				? { port: 'next', outputs: { text: found, preview: found.slice(0, 200), hasText: true, confidence: 0.94, words: words(found).length, ocr } }
				: { port: 'no-text', outputs: { text: '', preview: '', hasText: false, confidence: 0, words: 0, ocr } }
		}
		case 'avenvail.documents.read-text': {
			const found = (file ? textOf(file) : null)?.trim() || `Sample text of ${file?.detail.name ?? 'the document'}. In a real run Avenvail reads the text the document contains.`
			return { port: 'next', outputs: { text: found, preview: found.slice(0, 500), hasText: true, document: { simulated: true } } }
		}
		case 'avenvail.documents.save-email-attachments': {
			const attachments = attachmentsOf(settings.content)
			const reasonFor = (a: typeof attachments[number]) => a.size < Number(settings.minSizeKb ?? 0) * 1024
				? 'too-small'
				: a.size > (Number(settings.maxSizeMb) || Infinity) * 1024 * 1024
					? 'too-large'
					: mimeMatches((settings.fileTypes as string[] | null) ?? [], a.mimeType) ? null : 'file-type'
			const files = attachments.filter(a => !reasonFor(a)).map((a, i) => ({ id: `sample-attachment-${i + 1}`, ...a }))
			const skipped = attachments.filter(reasonFor).map(a => ({ name: a.name, reason: reasonFor(a) }))
			return { port: files.length ? 'next' : 'none-found', outputs: { files, count: files.length, skipped } }
		}
		case 'avenvail.core.already-in-library':
			return { port: 'no', outputs: { duplicate: false, count: 0, original: null } }
		case 'avenvail.media.compress-video': {
			const input = (settings.content ?? null) as { name?: string, size?: number } | null
			const name = `${(input?.name ?? file?.detail.name ?? 'video').replace(/\.[^.]+$/, '')}.mp4`
			const ratio = ({ h265: 0.65, av1: 0.5 } as Record<string, number>)[(settings.codec as string | undefined) ?? 'h264'] ?? 1
			const size = Math.max(1, Math.round((input?.size || file?.detail.size || 1_000_000) * 0.35 * ratio))
			return { port: 'next', outputs: { content: { type: 'content', name, mimeType: 'video/mp4', size }, skipped: false, skipReason: null } }
		}
		case 'avenvail.media.convert-video': {
			const input = (settings.content ?? null) as { name?: string, size?: number } | null
			const format = (settings.format as string | undefined) ?? 'mp4'
			const name = `${(input?.name ?? file?.detail.name ?? 'video').replace(/\.[^.]+$/, '')}.${format}`
			const mimeType = format === 'mov' ? 'video/quicktime' : format === 'mkv' ? 'video/x-matroska' : format === 'webm' ? 'video/webm' : 'video/mp4'
			const ratio = ({ h265: 0.65, av1: 0.5, vp9: 0.75 } as Record<string, number>)[(settings.codec as string | undefined) ?? 'h264'] ?? 1
			return { port: 'next', outputs: { content: { type: 'content', name, mimeType, size: Math.max(1, Math.round((input?.size || file?.detail.size || 1_000_000) * ratio)) } } }
		}
		case 'avenvail.media.extract-audio': {
			const input = (settings.content ?? null) as { name?: string } | null
			const [extension, mimeType] = audioFormats[(settings.format as string | undefined) ?? 'm4a'] ?? audioFormats.m4a!
			const seconds = file?.detail.media?.durationMs != null ? file.detail.media.durationMs / 1000 : 60
			const name = `${(input?.name ?? file?.detail.name ?? 'audio').replace(/\.[^.]+$/, '')}.${extension}`
			return { port: 'next', outputs: { content: { type: 'content', name, mimeType, size: Math.round(seconds * 20_000) } } }
		}
		case 'avenvail.media.extract-video-frame': {
			const input = (settings.content ?? null) as { name?: string } | null
			const format = (settings.format as string | undefined) ?? 'jpeg'
			const name = `${(input?.name ?? file?.detail.name ?? 'frame').replace(/\.[^.]+$/, '')}.${format === 'jpeg' ? 'jpg' : format}`
			return { port: 'next', outputs: { content: { type: 'content', name, mimeType: `image/${format}`, size: 180_000 } } }
		}
		case 'avenvail.media.make-gif': {
			const input = (settings.content ?? null) as { name?: string } | null
			const webp = settings.format === 'animated-webp'
			const name = `${(input?.name ?? file?.detail.name ?? 'clip').replace(/\.[^.]+$/, '')}.${webp ? 'webp' : 'gif'}`
			return { port: 'next', outputs: { content: { type: 'content', name, mimeType: webp ? 'image/webp' : 'image/gif', size: webp ? 900_000 : 6_500_000 } } }
		}
		case 'avenvail.media.trim-video':
		case 'avenvail.media.resize-video':
		case 'avenvail.media.change-frame-rate':
		case 'avenvail.media.modify-audio':
		case 'avenvail.media.remove-metadata': {
			const input = (settings.content ?? null) as { name?: string, mimeType?: string, pending?: string | null } | null
			const before = input?.pending ? [input.pending.charAt(0).toLowerCase() + input.pending.slice(1)] : []
			const pending = [...before, mediaEdit(node.id, settings)].join(', ')
			const content = {
				type: 'content',
				name: input?.name ?? file?.detail.name ?? 'video.mp4',
				mimeType: input?.mimeType ?? file?.detail.mimeType ?? 'video/mp4',
				size: 0,
				pending: pending.charAt(0).toUpperCase() + pending.slice(1),
			}
			return { port: 'next', outputs: { content, skipped: false, skipReason: null } }
		}
		default: {
			const outputs: Record<string, unknown> = {}
			for (const output of node.outputs) outputs[output.name] = placeholder(output.type, file)
			return { port: node.ports[0] ?? 'next', outputs }
		}
	}
}

/** Extract audio's formats: the extension and type of what it makes. */
const audioFormats: Record<string, [string, string]> = {
	m4a: ['m4a', 'audio/mp4'],
	mp3: ['mp3', 'audio/mpeg'],
	opus: ['opus', 'audio/ogg'],
	wav: ['wav', 'audio/wav'],
	flac: ['flac', 'audio/flac'],
}

/** Seconds in an ISO 8601 duration setting such as PT1M30S, or null when it's empty or isn't one. */
export function seconds(value: unknown) {
	if (typeof value !== 'string' || !value.trim()) return null
	try {
		const d = parseDuration(value)
		return d.days * 86400 + d.hours * 3600 + d.minutes * 60 + d.seconds
	}
	catch {
		return null
	}
}

function clockTime(total: number) {
	const whole = Math.floor(total)
	const h = Math.floor(whole / 3600)
	const m = Math.floor(whole / 60) % 60
	const s = String(whole % 60).padStart(2, '0')
	return h ? `${h}:${String(m).padStart(2, '0')}:${s}` : `${m}:${s}`
}

/** How an edit step describes the edit it adds, as the server's description of pending edits words it. */
export function mediaEdit(type: string, settings: Record<string, unknown>) {
	switch (type) {
		case 'avenvail.media.trim-video': {
			const start = seconds(settings.start) ?? 0
			const end = seconds(settings.end) ?? (seconds(settings.length) != null ? start + seconds(settings.length)! : null)
			if (end == null) return `trimmed from ${clockTime(start)}`
			return start ? `trimmed ${clockTime(start)} to ${clockTime(end)}` : `trimmed to the first ${clockTime(end)}`
		}
		case 'avenvail.media.resize-video': {
			const width = settings.maxWidth as number | undefined
			const height = settings.maxHeight as number | undefined
			return width && height ? `resized to fit ${width}×${height}` : width ? `resized to ${width} wide` : `resized to ${height ?? 720} high`
		}
		case 'avenvail.media.change-frame-rate':
			return `frame rate capped at ${settings.maxFrameRate ?? 30}`
		case 'avenvail.media.modify-audio':
			return settings.change === 'reencode' ? `audio re-encoded at ${settings.kilobits ?? 160} kbit/s` : 'audio removed'
		default:
			return settings.remove === 'all' ? 'all metadata removed' : 'location and device tags removed'
	}
}

/** What Read media metadata reads from the file's media details, as the server does. */
export function mediaOutputs(file: DemoFile): Record<string, unknown> {
	const media = file.detail.media ?? null
	const seconds = media?.durationMs != null ? media.durationMs / 1000 : null
	const hasVideo = media?.videoCodec != null || (media != null && file.detail.mimeType.startsWith('video/') && file.detail.width != null)
	const width = hasVideo ? file.detail.width ?? null : null
	const height = hasVideo ? file.detail.height ?? null : null
	return {
		found: media != null,
		duration: seconds != null ? `PT${seconds}S` : null,
		seconds,
		width,
		height,
		orientation: width != null && height != null ? (width > height ? 'landscape' : width < height ? 'portrait' : 'square') : null,
		hasVideo,
		hasAudio: media?.hasAudio ?? media?.audioCodec != null,
		format: media?.format ?? null,
		videoCodec: media?.videoCodec ?? null,
		audioCodec: media?.audioCodec ?? null,
		frameRate: media?.frameRate ?? null,
		bitrate: media?.bitrate ?? null,
		rotation: media?.rotation ?? null,
		audioChannels: media?.audioChannels ?? null,
		sampleRate: media?.sampleRate ?? null,
	}
}

function placeholder(type: string, file: DemoFile | null): unknown {
	switch (type) {
		case 'string': return 'sample'
		case 'number': return 0
		case 'boolean': return true
		case 'date-time': return new Date().toISOString()
		case 'string-list': return []
		case 'list': return []
		case 'content': return file ? { type: 'content', name: file.detail.name, mimeType: file.detail.mimeType, size: file.detail.size } : null
		case 'object': return { simulated: true }
		default: return null
	}
}

// Running -----------------------------------------------------------------------------------------------------------

export interface RunOptions {
	test: boolean
	externalProcessing?: boolean
	externalMutations?: boolean
	tagId?: string | null
	delayMs?: number
	/** Backdates a run: its clock starts here and ticks a little per step. */
	at?: string
	/** The run whose change started this one. */
	cause?: EventOrigin
	/** Trigger outputs from the event, such as a field's new and previous value. */
	trigger?: Record<string, unknown>
}

const testUploads: [string, string][] = [
	['IMG_2231.heic', 'image/heic'],
	['apartment-lease-2027.pdf', 'application/pdf'],
	['clip.mp4', 'video/mp4'],
	['voice-memo.m4a', 'audio/mp4'],
	['notes.txt', 'text/plain'],
	['photos.zip', 'application/zip'],
]

function fieldIds(settings: Record<string, unknown>) {
	const fields = (settings.fields as { id?: string }[] | undefined) ?? [settings.field as { id?: string } | undefined]
	return fields.map(f => f?.id).filter((id): id is string => !!id)
}

/** A made-up upload the trigger's File types let through, like the server's test payload. */
export function testUpload(types: string[]): [string, string] {
	const match = testUploads.find(([, mime]) => mimeMatches(types, mime))
	if (match) return match
	return ['test-upload', types.find(t => t.includes('/'))!.replace('/*', '/test')]
}

/** The trigger's outputs other than the file and tag: from the event, or made up for a test like the server does. */
function triggerValues(store: DemoStore, definition: Definition, file: DemoFile | null, options: RunOptions, now: string): Record<string, unknown> {
	const type = definition.trigger.type
	const settings = definition.trigger.settings ?? {}
	if (type.startsWith('avenvail.core.field-changed@')) {
		const fieldId = (options.trigger?.fieldId as string | undefined) ?? fieldIds(settings)[0] ?? null
		const current = file?.detail.fields.find(f => f.fieldId === fieldId)?.value ?? null
		return { fieldId, value: current, previous: null, ...options.trigger }
	}
	if (type.startsWith('avenvail.core.paste-saved@')) {
		const ext = file?.detail.name.split('.').pop()?.toLowerCase() ?? ''
		return { language: ext && !['txt', 'md'].includes(ext) ? ext : null }
	}
	if (type.startsWith('avenvail.core.file-processed@')) return { failed: false, waiting: false, hasTranscript: file ? hasTranscript(file) : false, ...options.trigger }
	if (type.startsWith('avenvail.core.schedule@')) return { scheduledAt: now }
	if (type.startsWith('avenvail.core.webhook@')) return { body: null, query: {}, headers: {}, method: 'POST', receivedAt: now, ...options.trigger }
	if (startsFromEmail(definition)) return { ...emailValues(now), ...options.trigger }
	if (type.startsWith('avenvail.core.upload-quarantined@')) {
		const [name, mimeType] = testUpload((settings.mimeTypes as string[] | undefined) ?? [])
		const expires = new Date(Date.parse(now) + 7 * 86_400_000).toISOString()
		return {
			name, mimeType, size: 2_481_152, workflow: 'Test upload', error: 'This is a test run: no upload was quarantined.',
			quarantinedAt: now, expiresAt: expires, url: `${location.origin}/automations/quarantine`,
		}
	}
	return {}
}

export const maxConcurrentRuns = 3
export const maxChainDepth = 3
export const maxRetainedRuns = 300

let activeRuns = 0
const waitingRuns: (() => void)[] = []

function acquireSlot(): Promise<void> {
	if (activeRuns < maxConcurrentRuns) {
		activeRuns++
		return Promise.resolve()
	}
	return new Promise(resolve => waitingRuns.push(resolve))
}

function releaseSlot() {
	const next = waitingRuns.shift()
	if (next) next()
	else activeRuns--
}

/** Mirrors the server's loop rules: a run's changes never start a workflow already in its chain, nor go past the depth limit. */
export function mayStart(workflowId: string, cause?: EventOrigin) {
	if (!cause) return true
	const chain = [...cause.ancestry, cause.workflowId]
	return !chain.includes(workflowId) && cause.depth < maxChainDepth
}

function pruneRuns(store: DemoStore) {
	const runs = store.state.runs
	for (let i = runs.length - 1; i >= 0 && runs.length > maxRetainedRuns; i--) {
		if (isTerminal(runs[i]!.run.state)) runs.splice(i, 1)
	}
}

function clock(store: DemoStore, options: RunOptions) {
	if (!options.at) return () => store.now()
	let ms = Date.parse(options.at)
	return () => new Date(ms += 700 + Math.floor(Math.random() * 900)).toISOString()
}

/** Steps that wait on the media worker in a real run. The demo shows their progress bar filling while it simulates them. */
const encodingSteps: ReadonlySet<string> = new Set(['avenvail.media.compress-video', 'avenvail.media.convert-video', 'avenvail.media.extract-audio', 'avenvail.media.extract-video-frame', 'avenvail.media.make-gif'])

/** Shows a waiting step's progress as an encode would, sending runs.progress as the server does. False when the demo was reset. */
async function simulateEncode(store: DemoStore, run: Api.WorkflowRunDetail, step: Api.WorkflowRunDetail['steps'][number], delay: number, generation: number) {
	const updates = 5
	for (let i = 0; i < updates; i++) {
		step.state = 'waiting'
		step.errorCode = 'media_encoding'
		step.errorMessage = 'Encoding.'
		step.progress = i / updates
		store.changed('runs.progress', { runIds: [run.run.id] })
		if (delay) await new Promise(r => setTimeout(r, delay))
		if (store.generation !== generation) {
			run.run.state = 'canceled'
			return false
		}
		if (run.run.cancelRequested) break
	}
	step.state = 'running'
	step.errorCode = null
	step.errorMessage = null
	step.progress = null
	return true
}

const terminal: Api.WorkflowRunItem['state'][] = ['succeeded', 'completed_with_errors', 'failed', 'canceled']

function successors(definition: Definition, from: string, port: string) {
	return definition.edges.filter(e => e.from === from && (e.port ?? 'next') === port).map(e => e.to)
}

export function triggerAccepts(store: DemoStore, definition: Definition, file: DemoFile | null, event: string, detail?: string, values?: Record<string, unknown>) {
	const type = definition.trigger.type
	const settings = definition.trigger.settings ?? {}
	if (!file) return false
	const kindOk = mimeMatches((settings.mimeTypes as string[] | undefined) ?? [], file.detail.mimeType)
	const folder = (settings.folder as { id?: string } | undefined)?.id
	const folderOk = !folder || (file.detail.folderId !== null && store.folderTree(folder).has(file.detail.folderId))
	if (type.startsWith('avenvail.core.file-uploaded@')) return event === 'file-uploaded' && file.origin !== 'paste' && kindOk && folderOk
	if (type.startsWith('avenvail.core.file-processed@')) {
		const complete = !values?.failed && !values?.waiting
		return event === 'file-processed' && kindOk && folderOk && (complete || settings.onlyComplete === false)
	}
	if (type.startsWith('avenvail.core.paste-saved@')) {
		const kind = settings.kind as string | undefined
		const code = !/\.(?:txt|md)$/i.test(file.detail.name)
		return event === 'file-uploaded' && file.origin === 'paste' && (!kind || kind === 'any' || (kind === 'code') === code) && folderOk
	}
	if (type.startsWith('avenvail.core.tag-added@')) {
		const tags = ((settings.tags as { id: string }[] | undefined) ?? []).map(t => t.id)
		return event === 'tag-added' && (!tags.length || tags.includes(detail ?? ''))
	}
	if (type.startsWith('avenvail.core.field-changed@')) {
		const fields = fieldIds(settings)
		const set = settings.onlyWhenSet === false || file.detail.fields.some(f => f.fieldId === detail)
		return event === 'field-changed' && (!fields.length || fields.includes(detail ?? '')) && set
	}
	return false
}

/** Starts a run and steps through it in the background, a beat per step, so pages can watch it progress. */
export function startRun(store: DemoStore, workflow: Api.WorkflowDetail, definition: Definition, subject: DemoFile | null, options: RunOptions) {
	return startRunAsync(store, workflow, definition, subject, options).run
}

/** Like startRun, and also returns a promise that settles when the run ends. */
export function startRunAsync(store: DemoStore, workflow: Api.WorkflowDetail, definition: Definition, subject: DemoFile | null, options: RunOptions) {
	const tick = clock(store, options)
	const now = tick()
	const queued = activeRuns >= maxConcurrentRuns
	const run: Api.WorkflowRunDetail = {
		run: {
			id: store.id(),
			workflowId: workflow.workflow.id,
			revisionId: store.id(),
			timeZone: definitionZones(definition, store.state.me).timeZone.id,
			state: queued ? 'queued' : 'running',
			subjectFileId: subject?.detail.id ?? null,
			retryNumber: 0,
			cancelRequested: false,
			createdAt: now,
			startedAt: now,
			completedAt: null,
			errorCode: null,
			errorMessage: null,
			historyDeleted: false,
			retryable: false,
			test: options.test,
			intake: false,
			subjectFileName: subject?.detail.name ?? null,
			testExternalProcessing: !!options.externalProcessing,
			testExternalMutations: !!options.externalMutations,
		},
		definition: definition as unknown as Api.JsonNode,
		steps: [definition.trigger, ...definition.steps].map(step => ({
			stepId: step === definition.trigger ? 'trigger' : (step as StepDef).id,
			nodeType: step.type,
			state: step === definition.trigger ? 'succeeded' : 'pending',
			port: step === definition.trigger ? 'next' : null,
			attempts: 0,
			continuationReason: null,
			resumeAt: null,
			errorCode: null,
			startedAt: step === definition.trigger ? now : null,
			completedAt: step === definition.trigger ? now : null,
			errorMessage: null,
			progress: null,
		})),
		history: [],
		reservation: null,
	}
	store.state.runs.unshift(run)
	pruneRuns(store)
	store.changed('runs.changed', { runIds: [run.run.id], workflowIds: [workflow.workflow.id], fileIds: subject ? [subject.detail.id] : [] })
	const done = execute(store, run, definition, subject, options, tick, store.generation)
	return { run, done }
}

async function execute(store: DemoStore, run: Api.WorkflowRunDetail, definition: Definition, subject: DemoFile | null, options: RunOptions, tick: () => string, generation: number) {
	await acquireSlot()
	try {
		if (store.generation !== generation) {
			run.run.state = 'canceled'
			return
		}
		if (run.run.state === 'queued') {
			run.run.state = 'running'
			store.changed('runs.changed', { runIds: [run.run.id] })
		}
		await runSteps(store, run, definition, subject, options, tick, generation)
	}
	finally {
		releaseSlot()
	}
}

async function runSteps(store: DemoStore, run: Api.WorkflowRunDetail, definition: Definition, subject: DemoFile | null, options: RunOptions, tick: () => string, generation: number) {
	const origin: EventOrigin = {
		workflowId: run.run.workflowId,
		runId: run.run.id,
		depth: options.cause ? options.cause.depth + 1 : 0,
		ancestry: options.cause ? [...options.cause.ancestry, options.cause.workflowId] : [],
	}
	const delay = options.delayMs ?? 450
	// A test works on a private copy of the file, so the library never changes.
	const file = subject && options.test ? structuredClone(subject) : subject
	const tagIds = options.tagId ? [options.tagId] : []
	const values: Values = {
		trigger: {
			...triggerValues(store, definition, file, options, run.run.startedAt ?? store.now()),
			file: file ? fileValue(store, file) : null,
			...(tagIds.length ? { tag: store.state.tags.find(t => t.id === tagIds[0]) ?? null } : {}),
		},
		...(file ? { subject: fileValue(store, file) } : {}),
		steps: {},
		run: { id: run.run.id, startedAt: run.run.startedAt, workflowId: run.run.workflowId, test: run.run.test },
		owner: { id: store.state.me.id, username: store.state.me.name },
	}
	const calendarZone = definition.schemaVersion === 1 ? undefined : run.run.timeZone
	const queue = successors(definition, 'trigger', 'next')
	const done = new Set<string>(['trigger'])
	let failed = false
	while (queue.length) {
		const id = queue.shift()!
		if (done.has(id)) continue
		done.add(id)
		const def = definition.steps.find(s => s.id === id)
		const step = run.steps.find(s => s.stepId === id)
		if (!def || !step) continue
		step.state = 'running'
		step.startedAt = tick()
		step.attempts = 1
		store.changed('runs.changed', { runIds: [run.run.id] })
		if (delay) await new Promise(r => setTimeout(r, delay))
		if (store.generation !== generation) {
			run.run.state = 'canceled'
			return
		}
		if (run.run.cancelRequested) break
		const node = nodeOf(store, def.type)
		if (node && encodingSteps.has(node.id)) {
			if (!await simulateEncode(store, run, step, delay, generation)) return
			if (run.run.cancelRequested) break
		}
		let settings: Record<string, unknown> = {}
		let port = 'next'
		let outputs: Record<string, unknown> = {}
		let log: string | null = null
		try {
			if (!node) throw new StepError('node_unknown', `There is no step type ${def.type}.`)
			settings = resolve(def.settings ?? {}, values, run.run.timeZone, definition.schemaVersion, node.settings as unknown as ObjectSchema) as Record<string, unknown>
			const result = isSimulated(node)
				? { ...sampleOutputs(store, node, settings, file), log: options.test ? placeholderLog : simulatedLog }
				: runLibraryStep(store, node, settings, file, options.test, origin, calendarZone)
			port = result.port
			outputs = result.outputs
			log = result.log ?? null
			if (calendarZone && node.id === 'avenvail.core.wait' && settings.until) {
				const wait = simulatedWait(settings.until, calendarZone)
				if (!wait) throw new StepError('wait_invalid', 'Choose a date and time.')
				log = [log, wait.adjustment, `Would resume at ${wait.resumeAt}.`].filter(Boolean).join('\n')
			}
			if (node.id === 'avenvail.core.stop') {
				step.state = 'succeeded'
				step.port = null
				step.completedAt = tick()
				record(run, def, step, settings, outputs, log)
				break
			}
			step.state = 'succeeded'
			step.port = port
		}
		catch (error) {
			const e = error instanceof StepError ? error : new StepError('step_failed', String(error))
			step.state = 'failed'
			step.errorCode = e.code
			step.errorMessage = e.message
			if (def.onError === 'route') port = 'error'
			else if (def.onError === 'continue') port = 'next'
			else failed = true
		}
		step.completedAt = tick()
		;(values.steps as Values)[id] = outputs
		if (file) (values.trigger as Values).file = values.subject = fileValue(store, file)
		record(run, def, step, settings, outputs, log)
		store.changed('runs.changed', { runIds: [run.run.id] })
		if (failed) break
		if (step.state === 'succeeded' || def.onError) queue.push(...successors(definition, id, port))
	}
	for (const step of run.steps) {
		if (step.state === 'pending') {
			step.state = 'skipped'
			step.completedAt = tick()
		}
		else if (run.run.cancelRequested && (step.state === 'running' || step.state === 'waiting')) {
			step.state = 'canceled'
			step.progress = null
			step.completedAt = tick()
		}
	}
	const errors = run.steps.some(s => s.state === 'failed')
	run.run.state = run.run.cancelRequested ? 'canceled' : failed ? 'failed' : errors ? 'completed_with_errors' : 'succeeded'
	const failedStep = run.steps.find(s => s.state === 'failed')
	run.run.errorCode = failed ? failedStep?.errorCode ?? null : null
	run.run.errorMessage = failed ? failedStep?.errorMessage ?? null : null
	run.run.retryable = failed && !run.run.test
	run.run.completedAt = tick()
	store.changed('runs.changed', { runIds: [run.run.id], workflowIds: [run.run.workflowId], fileIds: subject ? [subject.detail.id] : [] })
	store.changed('workflows.changed', { workflowIds: [run.run.workflowId] })
}

function record(run: Api.WorkflowRunDetail, def: StepDef, step: Api.StepItem, settings: Record<string, unknown>, outputs: Record<string, unknown>, log: string | null) {
	const definition = run.definition as unknown as Definition
	const minimal = (definition.options?.history ?? defaultHistory(definition)) === 'minimal'
	run.history.push({
		stepId: def.id,
		retryNumber: 0,
		nodeType: def.type,
		pluginRelease: '1.0.0',
		state: step.state,
		port: step.port,
		attempts: step.attempts,
		settings: minimal ? null : settings as Api.JsonNode,
		outputs: minimal || step.state === 'failed' ? null : outputs as Api.JsonNode,
		errorCode: step.errorCode,
		errorMessage: minimal ? null : step.errorMessage,
		log: minimal ? null : log,
		startedAt: step.startedAt,
		completedAt: step.completedAt ?? new Date().toISOString(),
	})
}

export function isTerminal(state: Api.WorkflowRunItem['state']) {
	return terminal.includes(state)
}

function requireSubject(file: DemoFile | null) {
	if (!file) throw new StepError('no_file', 'This step needs a file, and this run has none.')
	return file
}

/** Library steps run for real, on the demo library (or on the test's copy of the file). */
function runLibraryStep(store: DemoStore, node: Api.NodeItem, s: Record<string, unknown>, file: DemoFile | null, test: boolean, origin: EventOrigin, calendarZone?: string): { port: string, outputs: Record<string, unknown>, log?: string } {
	const write = (change: () => void) => {
		change()
		if (!test && file) touch(store, file)
	}
	// A step that works on a file an earlier step saved. The demo only pretends to save files, so it only pretends to change them.
	if (!file && s.target) return { ...sampleOutputs(store, node, s, file), log: simulatedLog }
	switch (node.id) {
		case 'avenvail.core.condition': {
			const rules = (s.rules as Parameters<typeof evaluateRule>[0][] | undefined) ?? []
			const evaluated = rules.map(rule => ruleResult(rule, calendarZone))
			const results = evaluated.map(r => r.met)
			const result = s.match === 'any' ? results.some(Boolean) : results.every(Boolean)
			const conditions = evaluated.map(r => r.reason ? { met: false, reason: r.reason } : { met: r.met })
			return { port: result ? 'true' : 'false', outputs: { result, conditions }, log: results.map((r, i) => `Rule ${i + 1}: ${rules[i]?.operator} → ${r ? 'True' : 'False'}`).join('\n') }
		}
		case 'avenvail.core.switch': {
			const cases = (s.cases as { value?: unknown, port: string }[] | undefined) ?? []
			const index = cases.findIndex(c => evaluateRule({ value: s.value, operator: 'equals', operand: c.value, caseSensitive: !!s.caseSensitive }, calendarZone))
			const port = cases[index]?.port ?? 'default'
			return { port, outputs: { case: port, caseNumber: index < 0 ? null : index + 1 } }
		}
		case 'avenvail.core.set-values': {
			const values = (s.values as { name: string, value: unknown }[] | undefined) ?? []
			return { port: 'next', outputs: Object.fromEntries(values.filter(v => v.value !== undefined).map(v => [v.name, v.value])) }
		}
		case 'avenvail.core.generate-value': {
			const kind = s.kind as string | undefined
			const value = kind === 'number'
				? Math.round((Number(s.min ?? 0) + Math.random() * (Number(s.max ?? 100) - Number(s.min ?? 0))) * 10 ** Number(s.decimals ?? 0)) / 10 ** Number(s.decimals ?? 0)
				: kind === 'uuid' ? crypto.randomUUID() : kind === 'pick' ? ((s.choices as unknown[] | undefined) ?? [])[Math.floor(Math.random() * ((s.choices as unknown[] | undefined)?.length ?? 1))] ?? null : randomCode(Number(s.length ?? 12))
			return { port: 'next', outputs: { value } }
		}
		case 'avenvail.core.rename': {
			const f = requireSubject(file)
			let name = text(s.name).trim()
			if (!name) throw new StepError('input_missing', 'The new name is empty.')
			const extension = f.detail.name.includes('.') ? f.detail.name.slice(f.detail.name.lastIndexOf('.')) : ''
			if (s.keepExtension !== false && extension && !name.toLowerCase().endsWith(extension.toLowerCase())) name += extension
			write(() => { f.detail.name = name })
			return { port: 'next', outputs: { name } }
		}
		case 'avenvail.core.move-to-folder': {
			const f = requireSubject(file)
			let folderId = s.originalFolder === true ? f.detail.folderId ?? null : (s.folder as { id?: string } | undefined)?.id ?? null
			const base = folderId ? store.folder(folderId) : null
			if (folderId && !base) throw new StepError('resource_missing', 'The folder no longer exists.')
			for (const part of text(s.createPath).split('/').map(p => p.trim()).filter(Boolean)) {
				let next = store.liveFolders().find(d => d.parentId === folderId && d.name.toLowerCase() === part.toLowerCase())
				if (!next) {
					next = { id: store.id(), parentId: folderId, name: part, createdAt: store.now(), revision: 1, trashedAt: null }
					if (!test) {
						store.state.folders.push(next)
						store.changed('folders.changed', { folderIds: [next.id] })
					}
				}
				folderId = next.id
			}
			write(() => { f.detail.folderId = folderId })
			const folder = folderId ? store.state.folders.find(d => d.id === folderId) : null
			return { port: 'next', outputs: { folder: folder ? { id: folder.id, name: folder.name, path: folderPath(store, folder.id) } : null } }
		}
		case 'avenvail.core.add-tags': {
			const f = requireSubject(file)
			const chosen = ((s.tags as { id?: string, name?: string }[] | undefined) ?? [])
				.map(t => store.state.tags.find(x => x.id === t.id)?.name ?? t.name ?? '')
			const names = [...new Set([...chosen, ...((s.names as unknown[] | undefined) ?? []).map(text)].filter(Boolean))]
			const tags = names.map((name) => {
				if (test) {
					const existing = store.state.tags.find(t => t.name.toLowerCase() === name.toLowerCase())
					const tag = existing ?? { id: store.id(), name }
					if (!f.detail.tags.some(t => t.id === tag.id)) f.detail.tags.push({ id: tag.id, name: tag.name })
					return { id: tag.id, name: tag.name }
				}
				const tag = addTag(store, f, name, origin)
				return { id: tag.id, name: tag.name }
			})
			return { port: 'next', outputs: { tags } }
		}
		case 'avenvail.core.remove-tags': {
			const f = requireSubject(file)
			const wanted = ((s.tags as { id?: string, name?: string }[] | undefined) ?? [])
			const removed = f.detail.tags.filter(t => wanted.some(w => w.id === t.id || (w.name && w.name.toLowerCase() === t.name.toLowerCase())))
			write(() => { f.detail.tags = f.detail.tags.filter(t => !removed.includes(t)) })
			return { port: 'next', outputs: { tags: removed } }
		}
		case 'avenvail.core.set-field': {
			const f = requireSubject(file)
			const fieldId = (s.field as { id?: string } | undefined)?.id ?? ''
			const field = store.state.fields.find(x => x.id === fieldId)
			if (!field) throw new StepError('resource_missing', 'The field no longer exists.')
			const date = calendarZone && field.type === 'date' ? workflowDate(s.value, calendarZone) : undefined
			const value = date ? toCalendarDate(date).toString() : s.value ?? null
			if (test) {
				f.detail.fields = f.detail.fields.filter(v => v.fieldId !== fieldId)
				if (value !== null && value !== '') f.detail.fields.push({ fieldId, key: field.key, label: field.label, type: field.type, value: value as Api.JsonNode, provenance: { source: 'workflow', tokenId: null, workflowId: origin.workflowId, workflowName: null, runId: origin.runId, stepId: null, at: store.now() } })
			}
			else {
				setField(store, f, fieldId, value, { source: 'workflow', workflowId: origin.workflowId, runId: origin.runId }, origin)
			}
			return { port: 'next', outputs: { value, written: value !== null && value !== '' } }
		}
		case 'avenvail.core.add-attachment': {
			const f = requireSubject(file)
			const id = store.id()
			const content = text(s.content)
			const kind = (s.kind as Api.AttachmentItem['kind'] | undefined) ?? 'text'
			const attachment: Api.AttachmentItem = { id, name: text(s.name) || 'notes.txt', kind, size: new Blob([content]).size, contentUrl: `/api/v1/files/${f.detail.id}/attachments/${id}/content`, createdAt: store.now(), provenance: { source: 'workflow', tokenId: null, workflowId: origin.workflowId, workflowName: null, runId: origin.runId, stepId: null, at: store.now() } }
			write(() => {
				f.detail.attachments = [...f.detail.attachments.filter(a => a.name !== attachment.name), attachment]
				f.attachmentTexts[id] = { text: content, from: null }
			})
			return { port: 'next', outputs: { attachment: { id, name: attachment.name, kind, size: attachment.size, createdAt: attachment.createdAt } } }
		}
		case 'avenvail.core.create-share': {
			const f = requireSubject(file)
			const url = `${store.state.instance.baseUrl}/s/${randomCode(43)}`
			if (!test) {
				store.state.shares.unshift({ id: store.id(), url, rawUrl: `${url}/raw`, createdAt: store.now(), expiresAt: null, revokedAt: null, active: true, hasPassword: false, maxDownloads: null, downloads: 0, views: 0, lastAccessedAt: null, name: null, kind: 'file', empty: false, includeCaptions: false, file: { id: f.detail.id, name: f.detail.name, mimeType: f.detail.mimeType, size: f.detail.size, contentUrl: f.detail.contentUrl, thumbnailUrl: f.detail.thumbnailUrl }, folder: null, fileCount: null, preview: null })
				store.changed('files.changed', { fileIds: [f.detail.id] })
			}
			return { port: 'next', outputs: { url, expiresAt: null }, log: test ? placeholderLog : undefined }
		}
		case 'avenvail.core.trash': {
			const f = requireSubject(file)
			if (!test) {
				f.trashedAt = store.now()
				store.changed('files.removed', { fileIds: [f.detail.id] })
			}
			return { port: 'next', outputs: {} }
		}
		case 'avenvail.core.stop':
			return { port: 'next', outputs: {} }
		case 'avenvail.core.load-content': {
			const f = requireSubject(file)
			return { port: 'next', outputs: { content: { type: 'content', name: f.detail.name, mimeType: f.detail.mimeType, size: f.detail.size } } }
		}
		case 'avenvail.media.read-metadata':
			return { port: 'next', outputs: mediaOutputs(requireSubject(file)) }
		default:
			return { ...sampleOutputs(store, node, s, file), log: simulatedLog }
	}
}
