import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { lexer } from 'marked'
import type { Token, Tokens } from 'marked'
import { parse as parseYaml } from 'yaml'
import { categories, integrations, workers } from './labels.ts'

export interface Inline { text: string, strong?: boolean, em?: boolean, code?: boolean, href?: string }
export type Block = { type: 'p', content: Inline[] } | { type: 'ul' | 'ol', items: Inline[][] }

export interface Connection {
	key: string
	name: string
	description: string | null
	required: boolean
	integration: string
	/** What it must provide, such as "Vision-capable AI connection". */
	requirement: string
}
export interface Setting { name: string, description: string | null, value: string | null }
export interface Resource { type: 'folder' | 'tag' | 'field', name: string, description: string | null }
export interface ExampleOutput {
	name?: string
	folder?: string
	tags?: string[]
	fields?: { name: string, value: string }[]
	attachments?: { name: string, text: string }[]
	/** attachment: the name of the file the message carried. */
	messages?: { to: string, text: string, attachment?: string, link?: string }[]
	/** Bytes before and after, when the run changed the file itself. */
	size?: { before: number, after: number }
	/** Copies sent to other services, and where they went. */
	sent?: { to: string, where: string }[]
	/** The upload an intake workflow failed on, held in quarantine. */
	quarantined?: { workflow: string, error: string }
	/** What a Transcribe step heard, as the spoken language and the transcript's text (long ones cut). */
	transcript?: { language: string, text: string }
	/** The upload's video before and after the run changed it, such as "MP4, H.264, 3840 × 2160, 4 s". */
	video?: { before: string, after: string }
	/**
	 * Files the run saved next to the input: subtitles with the start of their text, or new videos and animations with
	 * their folder and what they are (details, as in video).
	 */
	files?: { name: string, folder?: string, text?: string, details?: string }[]
}
export interface Example {
	avenvail: string
	date: string
	configuration: { label: string, value: string }[]
	/**
	 * paste: saved as a text paste. tag, field ("Name=value"): what was done to the file after the upload to start the run.
	 * folder: the folder it was uploaded into. failedIn: the upload workflow that failed on it.
	 */
	input: { file: string, name: string, type: string, paste?: boolean, tag?: string, field?: string, folder?: string, failedIn?: string }
	output: ExampleOutput
	/** The file in Avenvail after the run. */
	screenshot: string
	/** The name of the file the screenshot shows when it's one the run saved, not the input. */
	shown?: string
	/** A still of a video input that browsers can't all play (QuickTime, Matroska), shown in its place. */
	poster?: string
	/** A library search that finds the file after the run. */
	search?: { query: string, screenshot: string }
	/** What the run started from (the template's definition, resources and inputs, and the input file), and each screenshot it took. */
	hashes: { template: string, input: string, screenshots: Record<string, string> }
	assets: Record<string, { source: string, author: string, license: string }>
	/** Pixel sizes of the example's images. */
	sizes: Record<string, { width: number, height: number }>
	/** The input's text, for text inputs such as pastes, so the page can show it. */
	inputText?: string
	/** A v1 run is identified as historical. Only previews show unmatched captures. */
	match: 'current' | 'v1' | null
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
	/** Workers it needs that no connection setting names, such as Avenvail Media. */
	workers: { label: string, description: string, icon: string, docs: string, integration?: string }[]
	settings: Setting[]
	creates: Resource[]
	intro: Block[]
	makeItYours: Block[]
	setup: Block[]
	guide: string | null
	related: string[]
	/** Position in the Featured row (1 to 3); 0 when not featured. */
	featured: number
	example: Example | null
	published: boolean
	lastmod: string | null
	/** The canvas screenshot's size, once scripts/workflow-shots.mjs has taken it. */
	shot?: Shot | null
}

/** A template's canvas screenshots, as scripts/workflow-shots.mjs records them in shots.json. */
export interface Shot { width: number, height: number, vertical?: { width: number, height: number }, template?: string }

export interface Problem { slug: string, message: string, blocking: boolean }

const sections = { 'Make it yours': 'makeItYours', 'Set it up': 'setup' } as const
const exampleLimit = 1024 * 1024

/** What a connection must provide, in words: the integration, narrowed by the features its steps need. */
export function requirementOf(capability: string, features: string[]) {
	if (capability.startsWith('ai.')) return features.includes('images') ? 'Vision-capable AI connection' : 'AI connection'
	if (capability === 'ocr') return 'OCR connection'
	if (capability === 'notify') return 'Notification connection'
	return `${integrations[capability]?.label ?? capability} connection`
}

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

/** page.md: YAML front matter, a short introduction, then "## Make it yours" and an optional "## Set it up". Only text blocks are kept, so nothing in it becomes HTML. */
export function parsePage(source: string, slug: string, problems: Problem[]) {
	const match = /^---\r?\n([\s\S]*?)\r?\n---\r?\n([\s\S]*)$/.exec(source)
	if (!match) {
		problems.push({ slug, message: 'page.md must start with front matter between --- lines.', blocking: true })
		return null
	}
	const front = (parseYaml(match[1]!) ?? {}) as Record<string, unknown>
	for (const key of Object.keys(front)) {
		if (!['title', 'summary', 'guide', 'related', 'featured'].includes(key)) problems.push({ slug, message: `Unknown front matter "${key}".`, blocking: true })
		if (key === 'featured' && ![1, 2, 3].includes(front.featured as number)) problems.push({ slug, message: 'featured must be 1, 2 or 3: the Featured row holds three templates.', blocking: true })
	}
	const blocks: Record<'intro' | (typeof sections)[keyof typeof sections], Block[]> = { intro: [], makeItYours: [], setup: [] }
	let current: keyof typeof blocks | null = 'intro'
	for (const token of lexer(match[2]!)) {
		if (token.type === 'space') continue
		if (token.type === 'heading' && token.depth === 2) {
			current = sections[token.text as keyof typeof sections] ?? null
			if (!current) problems.push({ slug, message: `Unknown section "${token.text}". Use ${Object.keys(sections).join(', ')}.`, blocking: true })
			continue
		}
		if (!current) continue
		if (token.type === 'paragraph') blocks[current].push({ type: 'p', content: inline(token.tokens, slug, problems) })
		else if (token.type === 'list') blocks[current].push({ type: token.ordered ? 'ol' : 'ul', items: (token as Tokens.List).items.map(item => inline(item.tokens.flatMap(t => t.type === 'text' || t.type === 'paragraph' ? (t as Tokens.Text).tokens ?? [t] : [t]), slug, problems)) })
		else problems.push({ slug, message: `page.md uses ${token.type}, which template pages don't show.`, blocking: true })
	}
	const text = (key: string) => typeof front[key] === 'string' ? (front[key] as string).trim() : null
	const related = Array.isArray(front.related) ? front.related.map(String) : []
	return { title: text('title'), summary: text('summary'), guide: text('guide'), related, featured: [1, 2, 3].includes(front.featured as number) ? front.featured as number : 0, ...blocks }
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

/** Whether two JSON values are equal, whatever their key order. */
export function sameJson(a: unknown, b: unknown) {
	return JSON.stringify(canonical(a)) === JSON.stringify(canonical(b))
}

/** Changes whenever what the template does changes: its definition, resources or inputs. Its name, description and page don't count. */
export function templateHash(template: { id?: string, definition?: unknown, resources?: unknown, inputs?: unknown }) {
	const what = canonical({ definition: template.definition ?? null, resources: template.resources ?? [], inputs: template.inputs ?? [] })
	return `sha256-${createHash('sha256').update(JSON.stringify(what)).digest('hex')}`
}

// The 31 runs and canvases reviewed for the v2 migration. Keep the hashes of what actually ran.
// New captures always use the full current template hash, including its schema version.
const v1Captures: Record<string, string> = JSON.parse(readFileSync(join(import.meta.dirname, 'v1-captures.json'), 'utf8'))

function captureMatch(template: Parameters<typeof templateHash>[0], recorded?: string): Example['match'] {
	if (!recorded) return null
	if (recorded === templateHash(template)) return 'current'
	const definition = template.definition
	if (!template.id || v1Captures[template.id] !== recorded || !definition || typeof definition !== 'object'
		|| !('schemaVersion' in definition) || definition.schemaVersion !== 2) return null
	const original = { ...template, definition: { ...definition, schemaVersion: 1 } }
	return recorded === templateHash(original) ? 'v1' : null
}

/**
 * Why a template's canvas screenshots can't be shown: missing, taken of an older version of the template, or a file gone.
 * `dir` is where the template's canvas.webp and canvas-vertical.webp are.
 */
export function shotProblem(shot: Shot | undefined, template: Parameters<typeof templateHash>[0], dir: string) {
	if (!shot) return 'No canvas screenshots yet. Take them with pnpm workflow-shots.'
	if (!captureMatch(template, shot.template)) return 'The canvas screenshots show an older version of the template. Take them again with pnpm workflow-shots.'
	for (const file of ['canvas.webp', ...(shot.vertical ? ['canvas-vertical.webp'] : [])]) {
		if (!existsSync(join(dir, file))) return `${file} is missing. Take the screenshots again with pnpm workflow-shots.`
	}
	return null
}

/** Whether the after/search screenshots in an example folder are exactly the ones its result.json recorded. */
export function screenshotsMatch(exampleDir: string, screenshots: Record<string, string> | undefined) {
	if (!screenshots) return false
	const files = readdirSync(exampleDir)
	return files.filter(f => /^(after(-dark)?|search(-dark)?|before)\.webp$/.test(f)).every(f => f in screenshots)
		&& Object.entries(screenshots).every(([f, hash]) => files.includes(f) && fileHash(join(exampleDir, f)) === hash)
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
	messages: v => Array.isArray(v) && v.length > 0 && v.every(m => m && typeof m === 'object' && str(m.to) && str(m.text)
		&& (m.attachment === undefined || str(m.attachment)) && (m.link === undefined || (str(m.link) && /^https:\/\//.test(m.link)))
		&& Object.keys(m).every(k => ['to', 'text', 'attachment', 'link'].includes(k))),
	size: v => !!v && typeof v === 'object' && Number.isFinite((v as Record<string, unknown>).before) && Number.isFinite((v as Record<string, unknown>).after),
	sent: v => records(v, ['to', 'where']),
	quarantined: v => !!v && typeof v === 'object' && str((v as Record<string, unknown>).workflow) && str((v as Record<string, unknown>).error),
	transcript: v => !!v && typeof v === 'object' && str((v as Record<string, unknown>).language) && str((v as Record<string, unknown>).text),
	video: v => !!v && typeof v === 'object' && str((v as Record<string, unknown>).before) && str((v as Record<string, unknown>).after),
	files: v => Array.isArray(v) && v.length > 0 && v.every(f => f && typeof f === 'object' && str(f.name) && (str(f.text) || str(f.details))
		&& ['folder', 'text', 'details'].every(k => f[k] === undefined || str(f[k]))
		&& Object.keys(f).every(k => ['name', 'folder', 'text', 'details'].includes(k))),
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

/** Width and height of a PNG, JPEG or WebP image, or null for anything else. */
export function imageSize(data: Buffer): { width: number, height: number } | null {
	if (data.length > 24 && data.readUInt32BE(0) === 0x89504E47) return { width: data.readUInt32BE(16), height: data.readUInt32BE(20) }
	if (data.length > 30 && data.toString('ascii', 0, 4) === 'RIFF' && data.toString('ascii', 8, 12) === 'WEBP') {
		const chunk = data.toString('ascii', 12, 16)
		if (chunk === 'VP8X') return { width: data.readUIntLE(24, 3) + 1, height: data.readUIntLE(27, 3) + 1 }
		if (chunk === 'VP8L') {
			const bits = data.readUInt32LE(21)
			return { width: (bits & 0x3FFF) + 1, height: ((bits >> 14) & 0x3FFF) + 1 }
		}
		if (chunk === 'VP8 ') return { width: data.readUInt16LE(26) & 0x3FFF, height: data.readUInt16LE(28) & 0x3FFF }
		return null
	}
	if (data[0] === 0xFF && data[1] === 0xD8) {
		let i = 2
		while (i + 9 < data.length) {
			if (data[i] !== 0xFF) return null
			const marker = data[i + 1]!
			if (marker >= 0xC0 && marker <= 0xCF && ![0xC4, 0xC8, 0xCC].includes(marker)) return { width: data.readUInt16BE(i + 7), height: data.readUInt16BE(i + 5) }
			i += 2 + data.readUInt16BE(i + 2)
		}
	}
	return null
}

function readExample(dir: string, slug: string, template: Parameters<typeof templateHash>[0], problems: Problem[]): Example | null {
	const exampleDir = join(dir, 'example')
	if (!existsSync(join(exampleDir, 'result.json'))) return null
	const result = readJson<Omit<Example, 'assets' | 'sizes' | 'match' | 'inputText'>>(join(exampleDir, 'result.json'), slug, problems)
	const assets = existsSync(join(exampleDir, 'assets.json')) ? readJson<Example['assets']>(join(exampleDir, 'assets.json'), slug, problems) : null
	if (!result) return null
	const bad = (message: string) => problems.push({ slug, message: `example: ${message}`, blocking: true })
	if (!str(result.avenvail)) bad('result.json needs "avenvail", the version that ran it.')
	if (!/^\d{4}-\d{2}-\d{2}$/.test(result.date ?? '')) bad('result.json needs "date" as YYYY-MM-DD.')
	if (!Array.isArray(result.configuration) || !result.configuration.every(c => str(c.label) && str(c.value))) bad('result.json needs "configuration", a list of { label, value }.')
	if (!result.input || !str(result.input.file) || !str(result.input.name) || !str(result.input.type)) bad('result.json needs "input" with file, name and type.')
	if (!str(result.screenshot)) bad('result.json needs "screenshot", the file in Avenvail after the run. Capture it again with pnpm capture-example.')
	if (result.search && (!str(result.search.query) || !str(result.search.screenshot))) bad('result.json "search" needs query and screenshot.')
	const output = outputProblem(result.output)
	if (output) bad(`result.json ${output}`)
	if (!result.hashes || !str(result.hashes.template) || !str(result.hashes.input)) bad('result.json needs "hashes" for the template and input it ran. Capture it again with pnpm capture-example.')
	if (!assets) bad('assets.json is missing. List every example file with its source, author and licence.')
	const files = readdirSync(exampleDir).filter(f => f !== 'result.json' && f !== 'assets.json' && f !== 'capture.json')
	for (const file of files) {
		const entry = assets?.[file]
		if (!entry || !str(entry.source) || !str(entry.author) || !str(entry.license)) bad(`${file} needs source, author and license in assets.json.`)
		if (statSync(join(exampleDir, file)).size > exampleLimit) bad(`${file} is over 1 MB.`)
	}
	for (const file of Object.keys(assets ?? {})) {
		if (!files.includes(file)) bad(`assets.json lists ${file}, which isn't in example/.`)
	}
	if (result.shown !== undefined && !str(result.shown)) bad('result.json "shown" needs the name of the file the screenshot shows.')
	for (const shot of [result.screenshot, result.search?.screenshot, result.poster].filter(str)) {
		if (!files.includes(shot!)) bad(`the screenshot ${shot} isn't in example/.`)
	}
	const inputFound = !!result.input?.file && files.includes(result.input.file)
	if (result.input?.file && !inputFound) bad(`the input file ${result.input.file} isn't in example/.`)
	const sameRun = screenshotsMatch(exampleDir, result.hashes?.screenshots)
	if (!sameRun) problems.push({ slug, message: 'example: the screenshots aren\'t the ones this run took. Capture it again with pnpm capture-example.', blocking: false })
	const match = sameRun && inputFound && result.hashes?.input === fileHash(join(exampleDir, result.input.file))
		? captureMatch(template, result.hashes.template)
		: null
	const sizes: Example['sizes'] = {}
	for (const file of files) {
		const size = imageSize(readFileSync(join(exampleDir, file)))
		if (size) sizes[file] = size
	}
	const inputText = inputFound && String(result.input.type).startsWith('text/')
		? readFileSync(join(exampleDir, result.input.file), 'utf8').replace(/\r\n/g, '\n').slice(0, 4000)
		: undefined
	return { ...result, assets: assets ?? {}, sizes, match, inputText }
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
	stepTypes: string[]
	resources: { key: string, type: string, name: string, description: string | null, required: boolean, capability: string | null, features: string[] | null }[]
	inputs: { key: string, type: string, name: string, description: string | null, default: unknown, options: { value: string, label: string }[] | null }[]
}

function settingValue(input: CatalogItem['inputs'][number]) {
	if (input.default === null || input.default === undefined) return null
	if (input.type === 'choice') return input.options?.find(o => o.value === input.default)?.label ?? String(input.default)
	if (input.type === 'boolean') return input.default ? 'On' : 'Off'
	return String(input.default)
}

/**
 * Every template in the library with its page. A page is published once it has an introduction, at least two ways to make it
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
		const example = readExample(dir, slug, template, problems)
		const tips = page.makeItYours.reduce((n, b) => n + (b.type === 'p' ? 0 : b.items.length), 0)
		const missing = [
			page.intro.length ? null : 'an introduction before the first section',
			tips >= 2 ? null : 'at least two items under "Make it yours"',
			example ? null : 'a verified example (example/result.json)',
			!example || example.match ? null : 'an example captured from the current template and input (the template or input changed since, so capture it again)',
		].filter(Boolean)
		if (missing.length) problems.push({ slug, message: `Draft until it has ${missing.join(', ')}.`, blocking: false })

		const connections = item.resources.filter(r => r.type === 'connection' && r.capability)
		for (const r of connections) {
			if (!integrations[integrationOf(r.capability!)]) problems.push({ slug, message: `No website label for connections that provide ${r.capability}. Add one to website/workflows/labels.ts.`, blocking: true })
		}
		if (!item.category || !categories[item.category]) problems.push({ slug, message: `Category "${item.category}" has no website label. Add it to website/workflows/labels.ts.`, blocking: true })
		const aiNeeds = connections.filter(r => integrationOf(r.capability!) === 'ai')
		const connected = new Set(connections.map(r => integrationOf(r.capability!)))
		const needed = [...new Set(item.stepTypes.filter(t => workers[t]).map(t => workers[t]!))]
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
			integrations: [...new Set([...connected, ...needed.flatMap(w => w.integration ? [w.integration] : []), ...item.capabilities.filter(c => c === 'ai' || c === 'ocr')])],
			ai: aiNeeds.some(r => r.required) || (item.capabilities.includes('ai') && !aiNeeds.length) ? 'required' : aiNeeds.length ? 'optional' : 'none',
			overview: item.overview,
			connections: connections.map(r => ({ key: r.key, name: r.name, description: r.description, required: r.required, integration: integrationOf(r.capability!), requirement: requirementOf(r.capability!, r.features ?? []) })),
			workers: needed.filter(w => !w.integration || !connected.has(w.integration)),
			settings: item.inputs.map(i => ({ name: i.name, description: i.description, value: settingValue(i) })),
			creates: item.resources.filter(r => r.type !== 'connection').map(r => ({ type: r.type as Resource['type'], name: r.name, description: r.description })),
			intro: page.intro,
			makeItYours: page.makeItYours,
			setup: page.setup,
			guide: page.guide,
			related: page.related,
			featured: page.featured,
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

/**
 * Up to three pages for the same use case: the ones page.md names first, then the same category, shared keywords,
 * the same connections and the same kinds of folders, tags or fields. A page that shares only a connection isn't related.
 */
export function relatedPages(page: WorkflowPage, pages: readonly WorkflowPage[]) {
	const shared = <T>(a: T[], b: T[]) => a.filter(x => b.includes(x)).length
	const named = (p: WorkflowPage) => page.related.includes(p.slug) ? 100 - page.related.indexOf(p.slug) : 0
	const eligible = (p: WorkflowPage) => named(p) > 0 || p.category === page.category || shared(p.keywords, page.keywords) > 0
	const score = (p: WorkflowPage) => named(p)
		+ (p.category === page.category ? 10 : 0)
		+ 2 * shared(p.keywords, page.keywords)
		+ 3 * shared(p.connections.map(c => c.requirement), page.connections.map(c => c.requirement))
		+ shared([...new Set(p.creates.map(r => r.type))], [...new Set(page.creates.map(r => r.type))])
	return pages.filter(p => p.slug !== page.slug && eligible(p))
		.map(p => ({ p, s: score(p) }))
		.sort((a, b) => b.s - a.s || a.p.title.localeCompare(b.p.title))
		.slice(0, 3)
		.map(x => x.p.slug)
}

interface TemplateInput { key: string, name: string, type: string, default?: unknown, options?: { value: unknown, label: string }[] }
interface CaptureTemplate { resources: { key: string, type: string, name: string }[], inputs?: TemplateInput[] }
const modelLabels: Record<string, 'model' | 'decision' | 'extraction'> = { 'Model': 'model', 'Decision model': 'decision', 'Extraction model': 'extraction' }

/**
 * What a capture ran with, read back from its result.json so pnpm capture-examples can run it again: the service each
 * connection used, its models, the settings changed from their defaults and the notes.
 */
export function captureArgs(template: CaptureTemplate, result: { configuration: { label: string, value: string }[] }) {
	const services: Record<string, string> = {}
	const models: Partial<Record<'model' | 'decision' | 'extraction', string>> = {}
	const set: Record<string, string> = {}
	const notes: Record<string, string> = {}
	for (const { label, value } of result.configuration) {
		const resource = template.resources.find(r => r.type === 'connection' && r.name === label)
		const input = template.inputs?.find(i => i.name === label)
		if (resource) services[resource.key] = value
		else if (modelLabels[label]) models[modelLabels[label]] = value
		else if (input) {
			const raw = input.options?.find(o => o.label === value)?.value ?? value
			if (String(raw) !== String(input.default ?? '')) set[input.key] = String(raw)
		}
		else if (!label.startsWith('Model for ')) notes[label] = value
	}
	return { services, models, set, notes }
}
