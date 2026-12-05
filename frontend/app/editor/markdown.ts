import type { Nodes, Parents, PhrasingContent, Root, RootContent } from 'mdast'
import { fromMarkdown } from 'mdast-util-from-markdown'
import { gfmFromMarkdown, gfmToMarkdown } from 'mdast-util-gfm'
import { defaultHandlers, toMarkdown, type ConstructName, type Options, type Unsafe } from 'mdast-util-to-markdown'
import { toString } from 'mdast-util-to-string'
import { gfm } from 'micromark-extension-gfm'
import { splitTemplate, type DocNode } from '../utils/template'

type Mark = NonNullable<DocNode['marks']>[number]

const baseOptions: Options = {
	bullet: '-',
	emphasis: '*',
	strong: '*',
	rule: '-',
	fence: '`',
	fences: true,
	listItemIndent: 'one',
	extensions: [gfmToMarkdown()],
	handlers: { break: () => '\n' },
}

const phrasingSpans: ConstructName[] = ['autolink', 'destinationLiteral', 'destinationRaw', 'reference', 'titleQuote', 'titleApostrophe']

/**
 * The library escapes every `*` and `[`. A `*` only matters next to non-space, a `[` mid-line only when `](` could
 * close a link, and a `[` at a line start only when it could begin a definition or a task box.
 */
const relaxed: Unsafe[] = [
	{ atBreak: true, character: '[', after: '[^\\]\\n]*\\]:|[ xX]\\]' },
	{ character: '*', inConstruct: 'phrasing', notInConstruct: phrasingSpans, before: '\\S' },
	{ character: '*', inConstruct: 'phrasing', notInConstruct: phrasingSpans, after: '\\S' },
	{ character: ']', inConstruct: 'phrasing', notInConstruct: phrasingSpans, after: '[\\(\\[]' },
]

const inPhrasing = (p: Unsafe) => p.inConstruct === 'phrasing' || (Array.isArray(p.inConstruct) && p.inConstruct.includes('phrasing'))
const loose = (p: Unsafe) => ((p.character === '*' || p.character === '[') && (p.atBreak ? p.character === '[' && !p.after : inPhrasing(p)))
	|| ((p.character === ' ' || p.character === '\t') && p.inConstruct === 'phrasing')

const tunedOptions: Options = {
	...baseOptions,
	handlers: {
		...baseOptions.handlers,
		text(node, parent, state, info) {
			const all = state.unsafe
			state.unsafe = [...all.filter(p => !loose(p)), ...relaxed]
			try {
				return defaultHandlers.text(node, parent, state, info)
			}
			finally {
				state.unsafe = all
			}
		},
		link(node, parent, state, info) {
			const url = toString(node)
			const bare = url === node.url && !node.title && /^https?:\/\/[^\s<>]*[^\s<>.,:;!?'")*_~]$/.test(url)
				&& /^$|[\s(*_~]$/.test(info.before) && /^$|^\s/.test(info.after)
			return bare ? url : defaultHandlers.link(node, parent, state, info)
		},
	},
}

function parse(text: string): Root {
	return fromMarkdown(text, { extensions: [gfm()], mdastExtensions: [gfmFromMarkdown()] })
}

/** A tree for comparing two writings: positions dropped, line breaks as text, and spaces at line edges ignored. */
function shape(node: unknown): unknown {
	if (Array.isArray(node)) {
		const merged: unknown[] = []
		for (const child of node) {
			const c = child as { type?: string, value?: string }
			const text = c?.type === 'break' ? '\n' : c?.type === 'text' ? c.value ?? '' : null
			const last = merged.at(-1) as { type?: string, value: string } | undefined
			if (text !== null && last?.type === 'text') last.value += text
			else merged.push(text !== null ? { type: 'text', value: text } : shape(child))
		}
		return merged
			.map(c => (c as { type?: string }).type === 'text' ? { type: 'text', value: (c as { value: string }).value.replace(/^[ \t]+|[ \t]+$/gm, '') } : c)
			.filter(c => (c as { type?: string, value?: string }).type !== 'text' || (c as { value: string }).value)
	}
	if (!node || typeof node !== 'object') return node
	return Object.fromEntries(Object.entries(node).filter(([k]) => k !== 'position').map(([k, v]) => [k, shape(v)]))
}

/**
 * Writes each block with fewer escapes than the library's defaults and with spaces at line edges kept as typed, and
 * falls back to the library's own output where the parser would read the two differently.
 */
function write(blocks: RootContent[]) {
	return blocks.map((node) => {
		const tree: Root = { type: 'root', children: [node] }
		let breaks = 0
		if (node.type === 'paragraph') while (node.children.at(-1 - breaks)?.type === 'break') breaks++
		const end = (out: string) => out.replace(/\n+$/, '') + '\n'.repeat(breaks)
		const strict = end(toMarkdown(tree, baseOptions))
		const tuned = end(toMarkdown(tree, tunedOptions))
		if (tuned === strict) return tuned
		return JSON.stringify(shape(parse(tuned))) === JSON.stringify(shape(parse(strict))) ? tuned : strict
	}).join('\n\n')
}

function placeholderKey(text: string) {
	let key = 'AVENVAILMF'
	while (text.includes(key)) key += 'X'
	return key
}

const supportedTypes = new Set(['root', 'paragraph', 'heading', 'text', 'strong', 'emphasis', 'delete', 'inlineCode', 'code', 'link', 'list', 'listItem', 'blockquote', 'break', 'thematicBreak'])

function treeSupported(node: Nodes): boolean {
	if (!supportedTypes.has(node.type)) return false
	if (node.type === 'listItem' && node.checked != null) return false
	return 'children' in node ? (node.children as Nodes[]).every(treeSupported) : true
}

interface Source {
	tree: Root
	restore: (value: string) => string
	pattern: RegExp
	expressions: string[]
	source: string
}

function read(text: string, tokens: boolean): Source {
	const key = placeholderKey(text)
	const expressions: string[] = []
	const source = (tokens ? splitTemplate(text) : [{ text }]).map((s) => {
		if ('text' in s) return s.text
		expressions.push(s.expression)
		return `${key}${expressions.length - 1}Q`
	}).join('')
	const pattern = new RegExp(`${key}(\\d+)Q`, 'g')
	const restore = (value: string) => value.replace(pattern, (_, i: string) => expressions[Number(i)] ?? '')
	return { tree: parse(source), restore, pattern, expressions, source }
}

/** Markdown template text as an editor document, with placeholders as merge fields wherever they appear. */
export function markdownToDoc(text: string, tokens = true): DocNode {
	const { tree, restore, pattern, expressions, source } = read(text, tokens)

	function leaf(value: string, marks: Mark[]): DocNode[] {
		const out: DocNode[] = []
		const withMarks = (n: DocNode) => (marks.length ? { ...n, marks } : n)
		const push = (part: string) => {
			part.split('\n').forEach((line, i) => {
				if (i > 0) out.push({ type: 'hardBreak' })
				if (line) out.push(withMarks({ type: 'text', text: line }))
			})
		}
		let last = 0
		for (const match of value.matchAll(pattern)) {
			push(value.slice(last, match.index))
			out.push(withMarks({ type: 'mergeField', attrs: { expression: expressions[Number(match[1])] ?? '' } }))
			last = match.index + match[0].length
		}
		push(value.slice(last))
		return out
	}

	function inline(node: PhrasingContent | Nodes, marks: Mark[]): DocNode[] {
		const children = (n: Parents, add: Mark) => n.children.flatMap(c => inline(c, [...marks, add]))
		switch (node.type) {
			case 'text': return leaf(node.value, marks)
			case 'inlineCode': return leaf(node.value, [...marks, { type: 'code' }])
			case 'strong': return children(node, { type: 'bold' })
			case 'emphasis': return children(node, { type: 'italic' })
			case 'delete': return children(node, { type: 'strike' })
			case 'link': return children(node, { type: 'link', attrs: { href: restore(node.url) } })
			case 'break': return [{ type: 'hardBreak' }]
			default: return leaf(toString(node), marks)
		}
	}

	function block(node: RootContent): DocNode {
		const content = (n: Parents) => n.children.flatMap(c => inline(c, []))
		switch (node.type) {
			case 'paragraph': return { type: 'paragraph', content: content(node) }
			case 'heading': return { type: 'heading', attrs: { level: node.depth }, content: content(node) }
			case 'blockquote': return { type: 'blockquote', content: node.children.map(block) }
			case 'list': return node.ordered
				? { type: 'orderedList', attrs: { start: node.start ?? 1 }, content: node.children.map(block) }
				: { type: 'bulletList', content: node.children.map(block) }
			case 'listItem': return { type: 'listItem', content: node.children.length ? node.children.map(block) : [{ type: 'paragraph' }] }
			case 'thematicBreak': return { type: 'horizontalRule' }
			case 'code': {
				const value = restore(node.value)
				return { type: 'codeBlock', attrs: { language: node.lang ?? null }, ...(value ? { content: [{ type: 'text', text: value }] } : {}) }
			}
			default: return { type: 'paragraph', content: leaf(toString(node), []) }
		}
	}

	/** Puts back the spaces Markdown drops at the edges of a top-level paragraph's lines, so opening and saving keeps them. */
	function keepEdges(node: RootContent, doc: DocNode): DocNode {
		if (node.type !== 'paragraph' || !node.position || !doc.content) return doc
		const { start, end } = node.position
		const lines = source.split('\n').slice(start.line - 1, end.line)
		if (doc.content.filter(n => n.type === 'hardBreak').length !== lines.length - 1) return doc
		const lead = lines.map(line => /^[ \t]*/.exec(line)![0])
		const trail = lines.map(line => /[ \t]*$/.exec(line)![0])
		const out: DocNode[] = []
		const space = (text: string) => text && out.push({ type: 'text', text })
		let line = 0
		space(lead[0]!)
		for (const n of doc.content) {
			if (n.type === 'hardBreak') {
				space(trail[line]!)
				out.push(n)
				space(lead[++line]!)
			}
			else out.push(n)
		}
		space(trail[line]!)
		const next = tree.children[tree.children.indexOf(node) + 1]
		if (!next) for (const _ of source.slice(node.position.end.offset ?? source.length).matchAll(/\n/g)) out.push({ type: 'hardBreak' })
		return { ...doc, content: out }
	}

	/** Blank paragraphs the visual editor writes as extra blank lines between blocks. */
	function gap(node: RootContent, index: number): DocNode[] {
		const prev = tree.children[index - 1]
		if (!node.position || (prev && !prev.position)) return []
		const blank = prev ? node.position.start.line - prev.position!.end.line - 2 : node.position.start.line - 1
		return Array.from({ length: Math.max(0, Math.floor(blank / 2)) }, () => ({ type: 'paragraph' }))
	}

	const content = tree.children.flatMap((node, i) => [...gap(node, i), keepEdges(node, block(node))])
	return { type: 'doc', content: content.length ? content : [{ type: 'paragraph' }] }
}

const markOrder = ['link', 'bold', 'italic', 'strike', 'code']

function sortMarks(marks: Mark[] | undefined) {
	return [...(marks ?? [])].filter(m => markOrder.includes(m.type)).sort((a, b) => markOrder.indexOf(a.type) - markOrder.indexOf(b.type))
}

function sameMark(a: Mark, b: Mark) {
	return a.type === b.type && (a.type !== 'link' || a.attrs?.href === b.attrs?.href)
}

type Container = Extract<PhrasingContent, { children: PhrasingContent[] }>

/** Moves spaces at the edges of bold, italic, struck and linked text outside the delimiters, where Markdown needs them. */
function hoistSpaces(children: PhrasingContent[]): PhrasingContent[] {
	const out: PhrasingContent[] = []
	for (const child of children) {
		if (!('children' in child)) {
			out.push(child)
			continue
		}
		const inner = hoistSpaces(child.children)
		const first = inner[0]
		const last = inner.at(-1)
		const lead = first?.type === 'text' ? /^\s*/.exec(first.value)![0] : ''
		if (lead && first?.type === 'text') first.value = first.value.slice(lead.length)
		const trail = last?.type === 'text' ? /\s*$/.exec(last.value)![0] : ''
		if (trail && last?.type === 'text') last.value = last.value.slice(0, last.value.length - trail.length)
		const kept = inner.filter(c => c.type !== 'text' || c.value)
		if (lead) out.push({ type: 'text', value: lead })
		if (kept.length) out.push({ ...child, children: kept } as Container)
		if (trail) out.push({ type: 'text', value: trail })
	}
	return out.reduce<PhrasingContent[]>((merged, c) => {
		const prev = merged.at(-1)
		if (c.type === 'text' && prev?.type === 'text') prev.value += c.value
		else merged.push(c)
		return merged
	}, [])
}

function containerFor(mark: Mark, href: (value: string) => string): Container {
	switch (mark.type) {
		case 'link': return { type: 'link', url: href(String(mark.attrs?.href ?? '')), children: [] }
		case 'bold': return { type: 'strong', children: [] }
		case 'italic': return { type: 'emphasis', children: [] }
		default: return { type: 'delete', children: [] }
	}
}

export function docToMarkdown(doc: DocNode) {
	const content = doc.content ?? []
	if (content.length === 1 && content[0]!.type === 'paragraph' && !content[0]!.content?.length) return ''

	const expressions: string[] = []
	const all = JSON.stringify(doc)
	const key = placeholderKey(all)
	const field = (expression: string) => {
		if (!expressions.includes(expression)) expressions.push(expression)
		return `${key}${expressions.indexOf(expression)}Q`
	}
	const href = (value: string) => splitTemplate(value).map(s => 'text' in s ? s.text : field(s.expression)).join('')

	function inline(nodes: DocNode[] = []): PhrasingContent[] {
		const root: PhrasingContent[] = []
		const open: { mark: Mark, node: Container }[] = []
		const target = () => open.at(-1)?.node.children ?? root
		let code: { type: 'inlineCode', value: string } | null = null
		for (const node of nodes) {
			const marks = sortMarks(node.marks)
			const containers = marks.filter(m => m.type !== 'code')
			let keep = 0
			while (keep < open.length && keep < containers.length && sameMark(open[keep]!.mark, containers[keep]!)) keep++
			if (keep < open.length || keep < containers.length || !marks.some(m => m.type === 'code')) code = null
			open.length = keep
			for (const mark of containers.slice(keep)) {
				const container = containerFor(mark, href)
				target().push(container)
				open.push({ mark, node: container })
			}
			const value = node.type === 'mergeField' ? field(String(node.attrs?.expression ?? '')) : node.type === 'hardBreak' ? '\n' : node.text ?? ''
			if (marks.some(m => m.type === 'code') && node.type !== 'hardBreak') {
				if (!code) {
					code = { type: 'inlineCode', value: '' }
					target().push(code)
				}
				code.value += value
			}
			else if (node.type === 'hardBreak') target().push({ type: 'break' })
			else target().push({ type: 'text', value })
		}
		return hoistSpaces(root)
	}

	function block(node: DocNode): RootContent {
		switch (node.type) {
			case 'heading':
				return { type: 'heading', depth: Math.min(6, Math.max(1, Number(node.attrs?.level ?? 1))) as 1, children: inline(node.content) }
			case 'blockquote':
				return { type: 'blockquote', children: (node.content ?? []).map(block) as never }
			case 'bulletList':
			case 'orderedList':
				return {
					type: 'list',
					ordered: node.type === 'orderedList',
					start: node.type === 'orderedList' ? Number(node.attrs?.start ?? 1) : null,
					spread: false,
					children: (node.content ?? []).map(item => ({ type: 'listItem', spread: false, children: (item.content ?? []).map(block) as never })),
				}
			case 'horizontalRule':
				return { type: 'thematicBreak' }
			case 'codeBlock':
				return { type: 'code', lang: (node.attrs?.language as string | null) ?? null, value: (node.content ?? []).map(c => c.text ?? '').join('') }
			default:
				return { type: 'paragraph', children: inline(node.content) }
		}
	}

	const out = write(content.map(block))
	return out.replace(new RegExp(`${key}(\\d+)Q`, 'g'), (_, i: string) => expressions[Number(i)] ?? '')
}

function normalize(node: DocNode): unknown {
	const marks = sortMarks(node.marks).map(m => m.type === 'link' ? `link:${m.attrs?.href}` : m.type)
	const attrs = node.type === 'heading' ? { level: node.attrs?.level } : node.type === 'orderedList' ? { start: node.attrs?.start ?? 1 } : node.type === 'mergeField' ? { expression: node.attrs?.expression } : node.type === 'codeBlock' ? { language: node.attrs?.language ?? null } : undefined
	const content: unknown[] = []
	for (const child of node.content ?? []) {
		const last = content.at(-1) as { type: string, text: string, marks: string[] } | undefined
		const n = normalize(child) as { type: string, text?: string, marks: string[] }
		if (n.type === 'text' && last?.type === 'text' && last.marks.join() === n.marks.join()) last.text += n.text
		else content.push(n)
	}
	return { type: node.type, text: node.text, marks, attrs, content }
}

export function sameDoc(a: DocNode, b: DocNode) {
	return JSON.stringify(normalize(a)) === JSON.stringify(normalize(b))
}

export type MarkdownFit = 'exact' | 'rewrites' | 'unsupported'

/**
 * Whether the text can be edited visually: `exact` when it comes back unchanged, `rewrites` when the visual editor
 * would write the same document with different syntax, `unsupported` when something would be lost.
 */
export function markdownFit(text: string, tokens = true): MarkdownFit {
	if (!treeSupported(read(text, tokens).tree)) return 'unsupported'
	const doc = markdownToDoc(text, tokens)
	const written = docToMarkdown(doc)
	if (written === text) return 'exact'
	return sameDoc(doc, markdownToDoc(written, tokens)) ? 'rewrites' : 'unsupported'
}
