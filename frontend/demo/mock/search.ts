import type * as Api from '~/api/generated'
import type { DemoFile, DemoStore } from './store'
import { Problem } from './http'

// A browser copy of the server's search (docs/adr/0014-search-syntax.md), close enough for the demo's library.

const reserved = ['tag', 'type', 'in']
const categories = ['image', 'video', 'audio', 'document', 'text', 'archive', 'other']
const filterStart = /^([a-z0-9][a-z0-9_-]*)(:|>=|<=|>|<)/i

interface Token { start: number, length: number, negated: boolean, kind: 'word' | 'phrase' | 'filter', key: string | null, op: Api.SearchPart['op'], values: string[], quoted: boolean[] }

function readQuoted(q: string, i: number): [string, number] {
	let value = ''
	i += 1
	while (i < q.length && q[i] !== '"') {
		if (q[i] === '\\' && (q[i + 1] === '"' || q[i + 1] === '\\')) i += 1
		value += q[i]
		i += 1
	}
	return [value, i + 1]
}

export function tokenize(q: string): Token[] {
	const tokens: Token[] = []
	let i = 0
	while (i < q.length) {
		if (q[i] === ' ') {
			i += 1
			continue
		}
		const start = i
		let negated = false
		if (q[i] === '-') {
			negated = true
			i += 1
			if (i >= q.length || q[i] === ' ') continue
		}
		const filter = filterStart.exec(q.slice(i))
		if (filter) {
			const key = filter[1]!.toLowerCase()
			const op = (filter[2] === ':' ? ':' : filter[2]) as Api.SearchPart['op']
			i += filter[0].length
			let compare = op
			const gh = op === ':' ? /^(>=|<=|>|<)/.exec(q.slice(i)) : null
			if (gh) {
				compare = gh[1] as Api.SearchPart['op']
				i += gh[1]!.length
			}
			const values: string[] = []
			const quoted: boolean[] = []
			while (i < q.length && q[i] !== ' ') {
				if (q[i] === '"') {
					const [value, next] = readQuoted(q, i)
					values.push(value)
					quoted.push(true)
					i = next
				}
				else {
					let value = ''
					while (i < q.length && q[i] !== ' ' && q[i] !== ',' && q[i] !== '"') value += q[i++]
					if (value) {
						values.push(value)
						quoted.push(false)
					}
				}
				if (q[i] === ',') i += 1
			}
			tokens.push({ start, length: i - start, negated, kind: 'filter', key, op: compare, values, quoted })
			continue
		}
		if (q[i] === '"') {
			const [value, next] = readQuoted(q, i)
			i = next
			if (value.trim()) tokens.push({ start, length: Math.min(i, q.length) - start, negated, kind: 'phrase', key: null, op: null, values: [value], quoted: [true] })
			continue
		}
		let word = ''
		while (i < q.length && q[i] !== ' ' && q[i] !== '"') word += q[i++]
		tokens.push({ start, length: i - start, negated, kind: 'word', key: null, op: null, values: [word], quoted: [false] })
	}
	return tokens
}

export function fold(text: string) {
	return text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase()
}

export function words(text: string) {
	return fold(text).split(/[^\p{L}\p{N}]+/u).filter(Boolean)
}

function folderPath(store: DemoStore, id: string): string {
	const folder = store.state.folders.find(f => f.id === id)
	if (!folder) return ''
	return folder.parentId ? `${folderPath(store, folder.parentId)}/${folder.name}` : folder.name
}

function problem(code: string, message: string, args: Record<string, unknown> = {}): Api.SearchProblem {
	return { code, message, args }
}

export function parse(store: DemoStore, q: string): Api.SearchPart[] {
	return tokenize(q).map((token) => {
		const part: Api.SearchPart = { ...token, property: null, fieldId: null, fieldType: null, label: null, ids: [], problem: null, indexed: false }
		if (token.kind !== 'filter') return part
		const comparison = token.op !== ':'
		if (token.key === 'tag') {
			part.property = 'tag'
			part.label = 'Tag'
			for (const value of token.values) {
				const tag = store.state.tags.find(t => fold(t.name) === fold(value))
				if (tag) part.ids.push(tag.id)
				else part.problem ??= problem('unknown_tag', `No tag named ${value}`, { name: value })
			}
		}
		else if (token.key === 'type') {
			part.property = 'type'
			part.label = 'Type'
			if (!token.values.length) part.problem = problem('missing_value', 'Type needs a value')
			const unknown = token.values.find(v => !categories.includes(v.toLowerCase()))
			if (unknown) part.problem = problem('unknown_type', `${unknown} isn't a file type`, { value: unknown })
		}
		else if (token.key === 'in') {
			part.property = 'in'
			part.label = 'Folder'
			if (!token.values.length) part.problem = problem('missing_value', 'Folder needs a value')
			for (const value of token.values) {
				const matches = store.liveFolders().filter(f => fold(value.includes('/') ? folderPath(store, f.id) : f.name) === fold(value))
				if (matches.length === 1) part.ids.push(matches[0]!.id)
				else if (!matches.length) part.problem ??= problem('unknown_folder', `No folder named ${value}`, { name: value })
				else part.problem ??= problem('ambiguous_folder', `Several folders are named ${value}: ${matches.map(f => folderPath(store, f.id)).join(', ')}`, { name: value })
			}
		}
		else {
			const field = store.state.fields.find(f => f.key.toLowerCase() === token.key)
			if (!field) {
				part.problem = problem('unknown_field', `No field named ${token.key}`, { key: token.key })
				return part
			}
			Object.assign(part, { property: 'field', fieldId: field.id, fieldType: field.type, label: field.label, indexed: field.searchable })
			if (comparison && field.type !== 'number' && field.type !== 'date') part.problem = problem('not_comparable', `${field.label} is a ${field.type} field; compare numbers and dates only`, { label: field.label })
			else if (comparison && token.values.length !== 1) part.problem = problem('missing_value', `${field.label} needs a value to compare`)
			for (const value of token.values) {
				if (field.type === 'number' && Number.isNaN(Number(value))) part.problem ??= problem('not_a_number', `${value} isn't a number`, { value })
				if (field.type === 'date' && !/^\d{4}-\d{2}-\d{2}$/.test(value)) part.problem ??= problem('not_a_date', `${value} isn't a yyyy-MM-dd date`, { value })
				if (field.type === 'boolean' && !['yes', 'no', 'true', 'false'].includes(value.toLowerCase())) part.problem ??= problem('not_a_boolean', `${value} isn't yes or no`, { value })
				if (field.type === 'choice' && !field.options.some(o => fold(o) === fold(value))) part.problem ??= problem('not_an_option', `${value} isn't one of ${field.label}'s choices`, { value })
			}
		}
		if (comparison && token.key && reserved.includes(token.key)) part.problem ??= problem('not_comparable', `${part.label} can't be compared`)
		return part
	})
}

function fileType(mimeType: string) {
	if (mimeType.startsWith('image/')) return 'image'
	if (mimeType.startsWith('video/')) return 'video'
	if (mimeType.startsWith('audio/')) return 'audio'
	if (['application/pdf', 'application/rtf', 'application/epub+zip', 'message/rfc822', 'application/msword', 'application/vnd.ms-excel', 'application/vnd.ms-powerpoint'].includes(mimeType)
		|| mimeType.startsWith('application/vnd.openxmlformats-officedocument.') || mimeType.startsWith('application/vnd.oasis.opendocument.')) return 'document'
	if (mimeType.startsWith('text/') || mimeType === 'application/json' || mimeType === 'application/xml') return 'text'
	if (['application/zip', 'application/gzip', 'application/x-tar', 'application/x-7z-compressed', 'application/vnd.rar', 'application/x-bzip2', 'application/x-xz', 'application/zstd'].includes(mimeType)) return 'archive'
	return 'other'
}

export function typeOf(mimeType: string) {
	return fileType(mimeType)
}

function fieldText(value: unknown): string {
	if (value === null || value === undefined) return ''
	if (Array.isArray(value)) return value.map(fieldText).join(' ')
	return String(value)
}

function filterMatches(store: DemoStore, file: DemoFile, part: Api.SearchPart): boolean {
	const d = file.detail
	if (part.property === 'tag') return part.values.length ? d.tags.some(t => part.ids.includes(t.id)) : d.tags.length > 0
	if (part.property === 'type') return part.values.some(v => v.toLowerCase() === fileType(d.mimeType))
	if (part.property === 'in') return part.ids.some(id => d.folderId !== null && store.folderTree(id).has(d.folderId))
	const value = d.fields.find(f => f.fieldId === part.fieldId)?.value
	if (!part.values.length) return value !== null && value !== undefined && value !== ''
	if (value === null || value === undefined) return false
	const op = part.op
	return part.values.some((wanted) => {
		switch (part.fieldType) {
			case 'number': {
				const a = Number(value)
				const b = Number(wanted)
				return op === '>' ? a > b : op === '>=' ? a >= b : op === '<' ? a < b : op === '<=' ? a <= b : a === b
			}
			case 'date': {
				const a = String(value).slice(0, 10)
				return op === '>' ? a > wanted : op === '>=' ? a >= wanted : op === '<' ? a < wanted : op === '<=' ? a <= wanted : a === wanted
			}
			case 'boolean': return value === ['yes', 'true'].includes(wanted.toLowerCase())
			case 'choice': return fold(String(value)) === fold(wanted)
			case 'list': return Array.isArray(value) && value.some(item => fold(String(item)) === fold(wanted))
			default: {
				const want = words(wanted)
				const have = words(fieldText(value))
				return want.every(w => have.some(h => h.startsWith(w)))
			}
		}
	})
}

interface Source { kind: Api.SearchMatch['kind'], id: string | null, name: string | null, text: string, score: number, from?: string | null, fromName?: string | null, fromIcon?: string | null }

function sources(store: DemoStore, file: DemoFile): Source[] {
	const d = file.detail
	const list: Source[] = [{ kind: 'name', id: null, name: null, text: d.name, score: 40 }]
	for (const tag of d.tags) list.push({ kind: 'tag', id: tag.id, name: tag.name, text: tag.name, score: 30 })
	for (const field of d.fields) {
		const def = store.state.fields.find(f => f.id === field.fieldId)
		if (def?.searchable && ['text', 'long-text', 'choice', 'list'].includes(def.type)) list.push({ kind: 'field', id: field.fieldId, name: field.label, text: fieldText(field.value), score: 20 })
	}
	for (const attachment of d.attachments) {
		const stored = file.attachmentTexts[attachment.id]
		if (!stored || (attachment.provenance.source === 'transcript' && attachment.kind === 'json')) continue
		const node = stored.from ? store.catalog.nodes.find(n => n.type === stored.from) : null
		list.push({ kind: 'attachment', id: attachment.id, name: attachment.name, text: stored.text, score: 10, from: stored.from, fromName: node?.name ?? null, fromIcon: node?.icon ?? null })
	}
	return list
}

function sourceHas(source: Source, term: { kind: string, values: string[] }) {
	const text = term.kind === 'phrase' ? fold(source.text) : ''
	if (term.kind === 'phrase') return text.includes(fold(term.values[0]!))
	const w = fold(term.values[0]!)
	const found = words(source.text).some(h => h.startsWith(w)) || (source.kind === 'name' && fold(source.text).includes(w))
	return found
}

/** The text folded for matching, with the position in the original text of each folded character. */
function foldWithOffsets(text: string) {
	let byChar = ''
	const offsets: number[] = []
	for (let i = 0; i < text.length; i++) {
		const f = fold(text[i]!)
		byChar += f
		for (let j = 0; j < f.length; j++) offsets.push(i)
	}
	const whole = fold(text)
	return { folded: whole.length === byChar.length ? whole : byChar, offsets }
}

export function snippet(source: Pick<Source, 'text'>, terms: Pick<Api.SearchPart, 'values'>[]): Api.SnippetPart[] {
	const { folded, offsets } = foldWithOffsets(source.text)
	const hits: [number, number][] = []
	for (const term of terms) {
		const needle = fold(term.values[0] ?? '')
		if (!needle) continue
		let at = folded.indexOf(needle)
		while (at >= 0) {
			let to = offsets[at + needle.length - 1]! + 1
			while (to < source.text.length && !fold(source.text[to]!)) to++
			hits.push([offsets[at]!, to])
			at = folded.indexOf(needle, at + needle.length)
		}
	}
	hits.sort((a, b) => a[0] - b[0])
	const first = hits[0]?.[0] ?? 0
	const start = first > 100 ? first - 60 : 0
	const end = start + 160
	const parts: Api.SnippetPart[] = start ? [{ text: '…', hit: false }] : []
	let i = start
	for (const [from, to] of hits) {
		if (from < i || from >= end) continue
		if (from > i) parts.push({ text: source.text.slice(i, from), hit: false })
		parts.push({ text: source.text.slice(from, Math.min(to, end)), hit: true })
		i = Math.min(to, end)
	}
	if (i < Math.min(end, source.text.length)) parts.push({ text: source.text.slice(i, end), hit: false })
	return parts
}

export interface SearchResult { file: DemoFile, score: number, matches: Api.SearchMatch[] | null, matchedIn: Api.FileListItem['matchedIn'] }

const filterName = /^[\w-]+/
const filterOperators = new Set([':', '<', '>'])

/** A `name:value` or `name>value` filter word, as opposed to a search word. */
function isFilterWord(word: string) {
	const rest = word.startsWith('-') ? word.slice(1) : word
	const name = filterName.exec(rest)?.[0]
	return !!name && filterOperators.has(rest.charAt(name.length))
}

/** Applies `q` to the files in scope. Throws `search_invalid` like the server when a filter has a problem. */
export function search(store: DemoStore, files: DemoFile[], q: string): SearchResult[] {
	const parts = parse(store, q)
	const problems = parts.filter(p => p.problem)
	if (problems.length) throw new Problem(400, 'search_invalid', problems[0]!.problem!.message, { problems: problems.map(p => ({ ...p.problem, start: p.start, length: p.length })) })
	const terms = parts.filter(p => p.kind !== 'filter').slice(0, 8)
	const positive = terms.filter(t => !t.negated && t.values[0])
	const results: SearchResult[] = []
	const whole = fold(q.split(/\s+/).filter(word => !isFilterWord(word)).join(' ').replace(/"/g, '').trim())
	for (const file of files) {
		if (!parts.filter(p => p.kind === 'filter').every(p => filterMatches(store, file, p) !== p.negated)) continue
		const list = sources(store, file)
		if (terms.some(t => t.negated && list.some(s => sourceHas(s, t)))) continue
		let score = 0
		let ok = true
		for (const term of positive) {
			const hit = list.filter(s => sourceHas(s, term)).sort((a, b) => b.score - a.score)[0]
			if (!hit) {
				ok = false
				break
			}
			score += hit.kind === 'tag' && fold(hit.text) === fold(term.values[0]!) ? 35 : hit.score
		}
		if (!ok) continue
		if (whole && positive.length) {
			const name = fold(file.detail.name)
			const bare = name.replace(/\.[^.]+$/, '')
			score += name === whole || bare === whole ? 300 : name.startsWith(whole) ? 200 : name.includes(whole) ? 100 : 0
		}
		const matches = positive.length
			? list.filter(s => s.kind !== 'name' && positive.some(t => sourceHas(s, t))).sort((a, b) => b.score - a.score).slice(0, 3).map(s => ({ kind: s.kind, sourceId: s.id, sourceName: s.name, parts: snippet(s, positive), from: s.from ?? null, fromName: s.fromName ?? null, fromIcon: s.fromIcon ?? null }))
			: null
		const matchedIn = positive.length ? [...new Set(list.filter(s => positive.some(t => sourceHas(s, t))).map(s => s.kind))].sort() : null
		results.push({ file, score, matches, matchedIn })
	}
	return results
}

export function sortResults(results: SearchResult[], sort: string) {
	const byDate = (a: SearchResult, b: SearchResult) => b.file.detail.createdAt.localeCompare(a.file.detail.createdAt)
	const compare: Record<string, (a: SearchResult, b: SearchResult) => number> = {
		'newest': byDate,
		'oldest': (a, b) => -byDate(a, b),
		'name-asc': (a, b) => a.file.detail.name.localeCompare(b.file.detail.name, undefined, { numeric: true, sensitivity: 'base' }),
		'name-desc': (a, b) => b.file.detail.name.localeCompare(a.file.detail.name, undefined, { numeric: true, sensitivity: 'base' }),
		'size-asc': (a, b) => a.file.detail.size - b.file.detail.size,
		'size-desc': (a, b) => b.file.detail.size - a.file.detail.size,
		'best': (a, b) => b.score - a.score || byDate(a, b),
	}
	return [...results].sort(compare[sort] ?? byDate)
}
