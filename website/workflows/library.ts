import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { lexer } from 'marked'
import type { Token, Tokens } from 'marked'
import { parse as parseYaml } from 'yaml'
import { categories, integrations } from './labels.ts'

export interface Inline { text: string, strong?: boolean, em?: boolean, code?: boolean, href?: string }
export type Block = { type: 'p', content: Inline[] } | { type: 'ul' | 'ol', items: Inline[][] }

export interface Connection { key: string, name: string, description: string | null, required: boolean, integration: string }
export interface Setting { name: string, description: string | null, value: string | null }
export interface Resource { type: 'folder' | 'tag' | 'field', name: string, description: string | null }
export interface ExampleOutput {
	name?: string
	folder?: string
	tags?: string[]
	fields?: { name: string, value: string }[]
	attachments?: { name: string, text: string }[]
	messages?: { to: string, text: string }[]
}
export interface Example {
	avenvail: string
	date: string
	configuration: { label: string, value: string }[]
	input: { file: string, name: string, type: string }
	output: ExampleOutput
	/** What the run started from: the template's definition, resources and inputs, and the input file. */
	hashes: { template: string, input: string }
	assets: Record<string, { source: string, author: string, license: string }>
}

export interface WorkflowPage {
	slug: string
	id: string
	name: string
	title: string
	summary: string
	icon: string
	category: string
	keywords: string[]
	trigger: { type: string, name: string }
	integrations: string[]
	ai: 'none' | 'optional' | 'required'
	overview: string[]
	connections: Connection[]
	settings: Setting[]
	creates: Resource[]
	problem: Block[]
	makeItYours: Block[]
	setup: Block[]
	guide: string | null
	related: string[]
	example: Example | null
	published: boolean
	lastmod: string | null
	/** The canvas screenshot's size, once scripts/workflow-shots.mjs has taken it. */
	shot?: { width: number, height: number } | null
}

export interface Problem { slug: string, message: string, blocking: boolean }

const sections = { 'The problem': 'problem', 'Make it yours': 'makeItYours', 'Set it up': 'setup' } as const
const exampleLimit = 1024 * 1024

export function integrationOf(capability: string) {
	return capability.startsWith('ai.') ? 'ai' : capability
}

function inline(tokens: Token[] | undefined, slug: string, problems: Problem[], style: Omit<Inline, 'text'> = {}): Inline[] {
	const out: Inline[] = []
	for (const token of tokens ?? []) {
		switch (token.type) {
			case 'text':
			case 'escape':
				if ('tokens' in token && token.tokens?.length) out.push(...inline(token.tokens, slug, problems, style))
				else out.push({ ...style, text: (token as Tokens.Text).text })
				break
			case 'strong':
				out.push(...inline((token as Tokens.Strong).tokens, slug, problems, { ...style, strong: true }))
				break
			case 'em':
				out.push(...inline((token as Tokens.Em).tokens, slug, problems, { ...style, em: true }))
				break
			case 'codespan':
				out.push({ ...style, code: true, text: (token as Tokens.Codespan).text })
				break
			case 'link': {
				const link = token as Tokens.Link
				if (!/^(?:https:\/\/|\/)/.test(link.href)) problems.push({ slug, message: `Link "${link.href}" must start with https:// or /.`, blocking: true })
				out.push(...inline(link.tokens, slug, problems, { ...style, href: link.href }))
				break
			}
			case 'br':
				out.push({ ...style, text: ' ' })
				break
			default:
				problems.push({ slug, message: `page.md uses ${token.type}, which template pages don't show. Use paragraphs, lists, bold, italics, code and links.`, blocking: true })
		}
	}
	return out.map(i => ({ ...i, text: decode(i.text) }))
}

function decode(text: string) {
	return text.replace(/&(amp|lt|gt|quot|#39);/g, (_, e: string) => ({ 'amp': '&', 'lt': '<', 'gt': '>', 'quot': '"', '#39': '\'' })[e] ?? _)
}

/** page.md: YAML front matter, then "## The problem", "## Make it yours" and an optional "## Set it up". Only text blocks are kept, so nothing in it becomes HTML. */
export function parsePage(source: string, slug: string, problems: Problem[]) {
	const match = /^---\r?\n([\s\S]*?)\r?\n---\r?\n([\s\S]*)$/.exec(source)
	if (!match) {
		problems.push({ slug, message: 'page.md must start with front matter between --- lines.', blocking: true })
		return null
	}
	const front = (parseYaml(match[1]!) ?? {}) as Record<string, unknown>
	for (const key of Object.keys(front)) {
		if (!['title', 'summary', 'guide', 'related'].includes(key)) problems.push({ slug, message: `Unknown front matter "${key}".`, blocking: true })
	}
	const blocks: Record<(typeof sections)[keyof typeof sections], Block[]> = { problem: [], makeItYours: [], setup: [] }
	let current: keyof typeof blocks | null = null
	for (const token of lexer(match[2]!)) {
		if (token.type === 'space') continue
		if (token.type === 'heading' && token.depth === 2) {
			current = sections[token.text as keyof typeof sections] ?? null
			if (!current) problems.push({ slug, message: `Unknown section "${token.text}". Use ${Object.keys(sections).join(', ')}.`, blocking: true })
			continue
		}
		if (!current) {
			problems.push({ slug, message: 'Text before the first section. Start with "## The problem".', blocking: true })
			continue
		}
		if (token.type === 'paragraph') blocks[current].push({ type: 'p', content: inline(token.tokens, slug, problems) })
		else if (token.type === 'list') blocks[current].push({ type: token.ordered ? 'ol' : 'ul', items: (token as Tokens.List).items.map(item => inline(item.tokens.flatMap(t => t.type === 'text' || t.type === 'paragraph' ? (t as Tokens.Text).tokens ?? [t] : [t]), slug, problems)) })
		else problems.push({ slug, message: `page.md uses ${token.type}, which template pages don't show.`, blocking: true })
	}
	const text = (key: string) => typeof front[key] === 'string' ? (front[key] as string).trim() : null
	const related = Array.isArray(front.related) ? front.related.map(String) : []
	return { title: text('title'), summary: text('summary'), guide: text('guide'), related, ...blocks }
}

function readJson<T>(path: string, slug: string, problems: Problem[]): T | null {
	try {
		return JSON.parse(readFileSync(path, 'utf8')) as T
	}
	catch (e) {
		problems.push({ slug, message: `${path.split(/[\\/]/).slice(-2).join('/')} is not valid JSON: ${(e as Error).message}`, blocking: true })
		return null
	}
}

const str = (v: unknown) => typeof v === 'string' && v.trim().length > 0
const strings = (v: unknown) => Array.isArray(v) && v.length > 0 && v.every(str)
const records = (v: unknown, keys: string[]) => Array.isArray(v) && v.length > 0 && v.every(r => r && typeof r === 'object' && Object.keys(r).length === keys.length && keys.every(k => str((r as Record<string, unknown>)[k])))

function canonical(value: unknown): unknown {
	if (Array.isArray(value)) return value.map(canonical)
	if (value && typeof value === 'object') return Object.fromEntries(Object.keys(value).sort().map(k => [k, canonical((value as Record<string, unknown>)[k])]))
	return value
}

/** Changes whenever what the template does changes: its definition, resources or inputs. Its name, description and page don't count. */
export function templateHash(template: { definition?: unknown, resources?: unknown, inputs?: unknown }) {
	const what = canonical({ definition: template.definition ?? null, resources: template.resources ?? [], inputs: template.inputs ?? [] })
	return `sha256-${createHash('sha256').update(JSON.stringify(what)).digest('hex')}`
}

export function fileHash(path: string) {
	return `sha256-${createHash('sha256').update(readFileSync(path)).digest('hex')}`
}

const outputChecks: Record<keyof ExampleOutput, (v: unknown) => boolean> = {
	name: str,
	folder: str,
	tags: strings,
	fields: v => records(v, ['name', 'value']),
	attachments: v => records(v, ['name', 'text']),
	messages: v => records(v, ['to', 'text']),
}

/** Why the output can't be shown, or null when it can: every key known and well formed, and at least one. */
export function outputProblem(output: unknown) {
	if (!output || typeof output !== 'object' || Array.isArray(output)) return 'needs "output", what the run did.'
	const keys = Object.keys(output)
	const unknown = keys.filter(k => !(k in outputChecks))
	if (unknown.length) return `output has ${unknown.join(', ')}, which pages don't show. Use ${Object.keys(outputChecks).join(', ')}.`
	const bad = keys.filter(k => !outputChecks[k as keyof ExampleOutput]((output as Record<string, unknown>)[k]))
	if (bad.length) return `output ${bad.join(', ')} ${bad.length > 1 ? 'are' : 'is'} empty or malformed.`
	return keys.length ? null : 'output is empty, so the page would show no result.'
}

function readExample(dir: string, slug: string, template: Parameters<typeof templateHash>[0], problems: Problem[]): { example: Example, current: boolean } | null {
	const exampleDir = join(dir, 'example')
	if (!existsSync(join(exampleDir, 'result.json'))) return null
	const result = readJson<Omit<Example, 'assets'>>(join(exampleDir, 'result.json'), slug, problems)
	const assets = existsSync(join(exampleDir, 'assets.json')) ? readJson<Example['assets']>(join(exampleDir, 'assets.json'), slug, problems) : null
	if (!result) return null
	const bad = (message: string) => problems.push({ slug, message: `example: ${message}`, blocking: true })
	if (!str(result.avenvail)) bad('result.json needs "avenvail", the version that ran it.')
	if (!/^\d{4}-\d{2}-\d{2}$/.test(result.date ?? '')) bad('result.json needs "date" as YYYY-MM-DD.')
	if (!Array.isArray(result.configuration) || !result.configuration.every(c => str(c.label) && str(c.value))) bad('result.json needs "configuration", a list of { label, value }.')
	if (!result.input || !str(result.input.file) || !str(result.input.name) || !str(result.input.type)) bad('result.json needs "input" with file, name and type.')
	const output = outputProblem(result.output)
	if (output) bad(`result.json ${output}`)
	if (!result.hashes || !str(result.hashes.template) || !str(result.hashes.input)) bad('result.json needs "hashes" for the template and input it ran. Capture it again with pnpm capture-example.')
	if (!assets) bad('assets.json is missing. List every example file with its source, author and licence.')
	const files = readdirSync(exampleDir).filter(f => f !== 'result.json' && f !== 'assets.json')
	for (const file of files) {
		const entry = assets?.[file]
		if (!entry || !str(entry.source) || !str(entry.author) || !str(entry.license)) bad(`${file} needs source, author and license in assets.json.`)
		if (statSync(join(exampleDir, file)).size > exampleLimit) bad(`${file} is over 1 MB.`)
	}
	for (const file of Object.keys(assets ?? {})) {
		if (!files.includes(file)) bad(`assets.json lists ${file}, which isn't in example/.`)
	}
	const inputFound = !!result.input?.file && files.includes(result.input.file)
	if (result.input?.file && !inputFound) bad(`the input file ${result.input.file} isn't in example/.`)
	const current = result.hashes?.template === templateHash(template) && inputFound && result.hashes?.input === fileHash(join(exampleDir, result.input.file))
	return { example: { ...result, assets: assets ?? {} }, current }
}

function git(args: string[], cwd: string) {
	try {
		return execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim()
	}
	catch {
		return ''
	}
}

interface CatalogItem {
	id: string
	slug: string
	name: string
	description: string | null
	icon: string | null
	category: string | null
	keywords: string[]
	capabilities: string[]
	overview: string[]
	triggerType: string
	resources: { key: string, type: string, name: string, description: string | null, required: boolean, capability: string | null }[]
	inputs: { key: string, type: string, name: string, description: string | null, default: unknown, options: { value: string, label: string }[] | null }[]
}

function settingValue(input: CatalogItem['inputs'][number]) {
	if (input.default === null || input.default === undefined) return null
	if (input.type === 'choice') return input.options?.find(o => o.value === input.default)?.label ?? String(input.default)
	if (input.type === 'boolean') return input.default ? 'On' : 'Off'
	return String(input.default)
}

/**
 * Every template in the library with its page. A page is published once it has a problem, at least two ways to make it
 * yours and a verified example; the rest are drafts, which only a preview build shows.
 */
export function loadLibrary(root: string, steps: Record<string, { name: string }>) {
	const problems: Problem[] = []
	const catalog = JSON.parse(readFileSync(join(root, 'catalog.json'), 'utf8')) as CatalogItem[]
	const fullHistory = git(['rev-parse', '--is-shallow-repository'], root) === 'false'
	const slugs = readdirSync(root).filter(d => statSync(join(root, d)).isDirectory()).sort()
	const pages: WorkflowPage[] = []
	for (const slug of slugs) {
		const dir = join(root, slug)
		const item = catalog.find(c => c.slug === slug)
		if (!item) {
			problems.push({ slug, message: 'Not in catalog.json. Refresh it with UPDATE_WORKFLOW_CATALOG=1 (see the workflow-library README).', blocking: true })
			continue
		}
		if (!existsSync(join(dir, 'page.md'))) {
			problems.push({ slug, message: 'No page.md yet, so it has no page on the website.', blocking: false })
			continue
		}
		const page = parsePage(readFileSync(join(dir, 'page.md'), 'utf8'), slug, problems)
		if (!page) continue
		if (!page.title) problems.push({ slug, message: 'page.md needs a title.', blocking: true })
		if (page.guide && !page.guide.startsWith('/')) problems.push({ slug, message: 'guide is a docs path such as /guides/extract-receipts.', blocking: true })
		const template = JSON.parse(readFileSync(join(dir, 'template.json'), 'utf8'))
		const captured = readExample(dir, slug, template, problems)
		const example = captured?.example ?? null
		const tips = page.makeItYours.reduce((n, b) => n + (b.type === 'p' ? 0 : b.items.length), 0)
		const missing = [
			page.problem.length ? null : 'a "The problem" section',
			tips >= 2 ? null : 'at least two items under "Make it yours"',
			example ? null : 'a verified example (example/result.json)',
			!example || captured?.current ? null : 'an example captured from the current template and input (the template or input changed since, so capture it again)',
		].filter(Boolean)
		if (missing.length) problems.push({ slug, message: `Draft until it has ${missing.join(', ')}.`, blocking: false })

		const connections = item.resources.filter(r => r.type === 'connection' && r.capability)
		for (const r of connections) {
			if (!integrations[integrationOf(r.capability!)]) problems.push({ slug, message: `No website label for connections that provide ${r.capability}. Add one to website/workflows/labels.ts.`, blocking: true })
		}
		if (!item.category || !categories[item.category]) problems.push({ slug, message: `Category "${item.category}" has no website label. Add it to website/workflows/labels.ts.`, blocking: true })
		const aiNeeds = connections.filter(r => integrationOf(r.capability!) === 'ai')
		pages.push({
			slug,
			id: item.id,
			name: item.name,
			title: page.title ?? item.name,
			summary: page.summary ?? item.description ?? '',
			icon: item.icon ?? 'workflow',
			category: item.category ?? '',
			keywords: item.keywords,
			trigger: { type: item.triggerType, name: steps[item.triggerType]?.name ?? item.triggerType },
			integrations: [...new Set([...connections.map(r => integrationOf(r.capability!)), ...item.capabilities.filter(c => c === 'ai' || c === 'ocr')])],
			ai: aiNeeds.some(r => r.required) || (item.capabilities.includes('ai') && !aiNeeds.length) ? 'required' : aiNeeds.length ? 'optional' : 'none',
			overview: item.overview,
			connections: connections.map(r => ({ key: r.key, name: r.name, description: r.description, required: r.required, integration: integrationOf(r.capability!) })),
			settings: item.inputs.map(i => ({ name: i.name, description: i.description, value: settingValue(i) })),
			creates: item.resources.filter(r => r.type !== 'connection').map(r => ({ type: r.type as Resource['type'], name: r.name, description: r.description })),
			problem: page.problem,
			makeItYours: page.makeItYours,
			setup: page.setup,
			guide: page.guide,
			related: page.related,
			example,
			published: missing.length === 0,
			lastmod: fullHistory ? git(['log', '-1', '--format=%cI', '--', slug], root) || null : null,
		})
	}
	for (const page of pages) {
		for (const slug of page.related) {
			if (!pages.some(p => p.slug === slug)) problems.push({ slug: page.slug, message: `related lists "${slug}", which has no page.`, blocking: true })
		}
	}
	for (const item of catalog) {
		if (!slugs.includes(item.slug)) problems.push({ slug: item.slug, message: 'catalog.json lists a template with no folder. Refresh it with UPDATE_WORKFLOW_CATALOG=1.', blocking: true })
	}
	return { pages, problems }
}

/** Up to three other pages: the ones page.md names first, then the same category, then shared keywords. */
export function relatedPages(page: WorkflowPage, pages: readonly WorkflowPage[]) {
	const others = pages.filter(p => p.slug !== page.slug)
	const score = (p: WorkflowPage) => (page.related.includes(p.slug) ? 100 - page.related.indexOf(p.slug) : 0)
		+ (p.category === page.category ? 10 : 0)
		+ p.keywords.filter(k => page.keywords.includes(k)).length
	return others.map(p => ({ p, s: score(p) })).filter(x => x.s > 0).sort((a, b) => b.s - a.s).slice(0, 3).map(x => x.p.slug)
}
