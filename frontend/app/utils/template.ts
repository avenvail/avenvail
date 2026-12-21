/** Template text as the backend reads it (Avenvail.Api Templates): literal text with `{{ path | filter: args }}` placeholders. */

export const templateFilters = ['date', 'lower', 'upper', 'slug', 'truncate', 'replace', 'default', 'optional', 'size', 'join', 'json', 'add'] as const

const placeholderPattern = /\{\{([\s\S]*?)\}\}/g
const pathPattern = /^(trigger|subject|run|owner|steps\.[a-z0-9][a-z0-9-]*)(\.[A-Za-z0-9_-]+){0,12}$/
const argPattern = /'([^']*)'|"([^"]*)"|(-?[0-9]+(?:\.[0-9]+)?)/g
const addUnits = ['days', 'weeks', 'months', 'years']
const leftoverPattern = /[^,\s]/
const wholeNumberPattern = /^-?\d+$/

export interface TemplateFilter {
	name: string
	args: string[]
}

export interface TemplateExpression {
	expression: string
	path: string
	filters: TemplateFilter[]
	error: 'path' | 'filter' | 'add' | null
}

export type TemplateSegment = { text: string } | { expression: string }

function splitPipes(inner: string) {
	const parts: string[] = []
	let current = ''
	let quote: string | null = null
	for (const c of inner) {
		if (quote === null && (c === '\'' || c === '"')) quote = c
		else if (quote === c) quote = null
		if (c === '|' && quote === null) {
			parts.push(current)
			current = ''
			continue
		}
		current += c
	}
	parts.push(current)
	return parts
}

/** Matches the backend's check of add: a whole number from -10000 to 10000, then an optional quoted unit. */
function validAdd(args: string[], text: string) {
	if (leftoverPattern.test(text.replace(argPattern, ''))) return false
	const n = Number(args[0])
	return args.length >= 1 && args.length <= 2 && wholeNumberPattern.test(args[0]!) && Math.abs(n) <= 10000 && (args.length === 1 || addUnits.includes(args[1]!))
}

export function parseExpression(expression: string): TemplateExpression {
	const inner = expression.startsWith('{{') && expression.endsWith('}}') ? expression.slice(2, -2) : expression
	const parts = splitPipes(inner)
	const path = parts[0]!.trim()
	let error: TemplateExpression['error'] = pathPattern.test(path) ? null : 'path'
	const filters = parts.slice(1).map((part) => {
		const colon = part.indexOf(':')
		const name = (colon < 0 ? part : part.slice(0, colon)).trim()
		if (!error && !(templateFilters as readonly string[]).includes(name)) error = 'filter'
		const text = colon < 0 ? '' : part.slice(colon + 1)
		const args = [...text.matchAll(argPattern)].map(m => m[1] ?? m[2] ?? m[3] ?? '')
		if (!error && name === 'add' && !validAdd(args, text)) error = 'add'
		return { name, args }
	})
	return { expression, path, filters, error }
}

export function expressionFor(path: string) {
	return `{{ ${path} }}`
}

/** Replaces the path of an expression and keeps its filters and spacing. */
export function replacePath(expression: string, path: string) {
	const match = /^(\{\{\s*)([^|}]*?)(\s*(?:\|[\s\S]*)?\}\})$/.exec(expression)
	return match ? `${match[1]}${path}${match[3]}` : expressionFor(path)
}

export function splitTemplate(text: string): TemplateSegment[] {
	const segments: TemplateSegment[] = []
	let last = 0
	for (const match of text.matchAll(placeholderPattern)) {
		if (match.index! > last) segments.push({ text: text.slice(last, match.index) })
		segments.push({ expression: match[0] })
		last = match.index! + match[0].length
	}
	if (last < text.length) segments.push({ text: text.slice(last) })
	return segments
}

/** Whether the text has an opening or closing brace pair outside a placeholder, which the backend rejects. */
export function hasUnclosedPlaceholder(text: string) {
	const stripped = text.replace(placeholderPattern, '')
	return stripped.includes('{{') || stripped.includes('}}')
}

export interface DocNode {
	type: string
	attrs?: Record<string, unknown>
	marks?: { type: string, attrs?: Record<string, unknown> }[]
	text?: string
	content?: DocNode[]
}

export function inlineContent(text: string): DocNode[] {
	return splitTemplate(text).map(s => 'expression' in s
		? { type: 'mergeField', attrs: { expression: s.expression } }
		: { type: 'text', text: s.text })
}

/** Plain text as paragraphs, one per line. Placeholders spanning lines stay whole. */
export function plainToDoc(text: string, tokens = true): DocNode {
	const lines: DocNode[][] = [[]]
	for (const segment of tokens ? splitTemplate(text) : [{ text }]) {
		if ('expression' in segment) {
			lines.at(-1)!.push({ type: 'mergeField', attrs: { expression: segment.expression } })
			continue
		}
		segment.text.split('\n').forEach((line, i) => {
			if (i > 0) lines.push([])
			if (line) lines.at(-1)!.push({ type: 'text', text: line })
		})
	}
	return { type: 'doc', content: lines.map(content => content.length ? { type: 'paragraph', content } : { type: 'paragraph' }) }
}

function inlineText(nodes: DocNode[] | undefined): string {
	return (nodes ?? []).map((n) => {
		if (n.type === 'text') return n.text ?? ''
		if (n.type === 'mergeField') return String(n.attrs?.expression ?? '')
		if (n.type === 'hardBreak') return '\n'
		return inlineText(n.content)
	}).join('')
}

export function docToPlain(doc: DocNode): string {
	return (doc.content ?? []).map(block => inlineText(block.content)).join('\n')
}

const allowedSchemes = ['http:', 'https:', 'mailto:']

/** Whether a link address is safe to send and preview: http, https, mailto or a value from the run, possibly inside one. */
export function safeHref(href: string) {
	const value = href.trim()
	if (!value) return false
	if (value.startsWith('{{')) return true
	// eslint-disable-next-line no-control-regex
	const scheme = /^([a-z][a-z0-9+.-]*:)/i.exec(value.replace(/[\u0000- ]/g, ''))?.[1]?.toLowerCase()
	return !!scheme && allowedSchemes.includes(scheme)
}
