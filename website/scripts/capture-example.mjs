#!/usr/bin/env node
// Runs a library template on a real Avenvail and saves what it did as the template's verified example.
// Usage: pnpm capture-example <slug> --url http://localhost:8080 --user maya --file input.png --name "Screenshot 2026-12-07 101500.png"
//          --connection ai="Ollama" [--connection notify="Discord"] [--set max-tags=3] [--note "OCR worker=Tesseract 5.3.4"] [--search word]
// --search also screenshots a library search for a word the run made findable.
// --paste saves the file as a text paste. --tag <name> or --field "<name>=<value>" then tags the file or sets a field,
// for templates that run on Tag added or Field changed. --folder <name> uploads into a folder the template made.
// --fails-in <slug> turns on that library upload template first, so the upload lands in quarantine (for Upload quarantined).
// The password comes from AVENVAIL_PASSWORD. Use a throwaway instance: the run creates a workflow, folders, tags and fields,
// and the uploaded file is moved to Trash at the end.
// The input file must already be in workflow-library/<slug>/example/ and listed in its assets.json.
import { execFileSync } from 'node:child_process'
import { copyFileSync, mkdtempSync, readdirSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { parseArgs } from 'node:util'
import { chromium } from 'playwright'
import sharp from 'sharp'
import { fileHash, outputProblem, templateHash } from '../workflows/library.ts'

const { values: args, positionals } = parseArgs({
	allowPositionals: true,
	options: {
		'url': { type: 'string', default: 'http://localhost:8080' },
		'user': { type: 'string' },
		'file': { type: 'string' },
		'name': { type: 'string' },
		'type': { type: 'string' },
		'connection': { type: 'string', multiple: true, default: [] },
		'set': { type: 'string', multiple: true, default: [] },
		'note': { type: 'string', multiple: true, default: [] },
		'search': { type: 'string' },
		'paste': { type: 'boolean' },
		'tag': { type: 'string' },
		'field': { type: 'string' },
		'folder': { type: 'string' },
		'fails-in': { type: 'string' },
	},
})
const slug = positionals[0]
const password = process.env.AVENVAIL_PASSWORD
if (!slug || !args.user || !password || !args.file || !args.name) {
	console.error('Usage: pnpm capture-example <slug> --user <name> --file <file in example/> --name <upload name> [--connection key=<connection name>] (password in AVENVAIL_PASSWORD)')
	process.exit(2)
}

const dir = resolve(import.meta.dirname, '../../workflow-library', slug)
const exampleDir = join(dir, 'example')
const template = JSON.parse(readFileSync(join(dir, 'template.json'), 'utf8'))
const assets = JSON.parse(readFileSync(join(exampleDir, 'assets.json'), 'utf8'))
if (!assets[args.file]) throw new Error(`${args.file} isn't listed in example/assets.json. Add its source, author and license first.`)
const types = { '.png': 'image/png', '.jpg': 'image/jpeg', '.jpeg': 'image/jpeg', '.webp': 'image/webp', '.pdf': 'application/pdf', '.txt': 'text/plain', '.mp3': 'audio/mpeg', '.m4a': 'audio/mp4', '.mp4': 'video/mp4', '.mov': 'video/quicktime', '.webm': 'video/webm' }
const mimeType = args.type ?? types[args.file.slice(args.file.lastIndexOf('.')).toLowerCase()]
if (!mimeType) throw new Error('Pass --type with the input file\'s MIME type.')
const pairs = list => Object.fromEntries(list.map((s) => {
	const i = s.indexOf('=')
	if (i < 1) throw new Error(`Expected key=value, got "${s}".`)
	return [s.slice(0, i), s.slice(i + 1)]
}))

const base = args.url.replace(/\/$/, '')
/** Links into the capture instance, shown on a stand-in origin: the instance is gone after the capture. */
const exampleLink = url => url.startsWith(`${base}/`) ? `https://files.example.com${url.slice(base.length)}` : url
let cookie = ''
async function call(method, path, body, raw = false) {
	const headers = { 'Origin': base, 'X-Avenvail-Request': '1', ...(cookie && { Cookie: cookie }) }
	if (body && !(body instanceof FormData)) headers['Content-Type'] = 'application/json'
	const res = await fetch(base + path, { method, headers, body: body instanceof FormData ? body : body && JSON.stringify(body) })
	const set = res.headers.getSetCookie?.() ?? []
	if (set.length) cookie = set.map(c => c.split(';')[0]).join('; ')
	if (!res.ok) throw new Error(`${method} ${path}: ${res.status} ${await res.text()}`)
	if (raw === 'bytes') return Buffer.from(await res.arrayBuffer())
	if (raw) return res.text()
	return res.status === 204 ? null : res.json()
}

await call('POST', '/api/v1/auth/login', { userName: args.user, password })
const instance = await call('GET', '/api/v1/instance')
if (instance.version.startsWith('0.0.0') || instance.version === 'unknown') throw new Error(`The instance reports version ${instance.version}. Run a release image, or build with -p:InformationalVersion=<version>, so the example says what it ran on.`)
const connectionTypes = (await call('GET', '/api/v1/connection-types')).items
const connectionList = (await call('GET', '/api/v1/connections/')).items

const stepTypes = template.definition.steps.map(step => step.type)
const uses = pattern => stepTypes.some(t => pattern.test(t))

/** The models a connection's settings name, labelled by what they do, leaving out ones no step of the template uses. */
function connectionModels(settings, typeId) {
	const models = []
	for (const [key, value] of Object.entries(settings)) {
		if (!/model$/i.test(key) || typeof value !== 'string' || !value) continue
		if (/decision/i.test(key)) {
			if (uses(/\.ai\.(detect|classify)@/)) models.push({ label: 'Decision model', value })
		}
		else if (/extraction/i.test(key)) {
			if (uses(/\.ai\.extract@/)) models.push({ label: 'Extraction model', value })
		}
		else if (/transcription/i.test(key) || /\.transcription\./.test(typeId)) {
			if (uses(/\.transcription\.transcribe@/)) models.push({ label: 'Transcription model', value })
		}
		else models.push({ label: 'Model', value })
	}
	return models
}

const configuration = []
const connectionName = {}
const resources = {}
for (const [key, name] of Object.entries(pairs(args.connection))) {
	const connection = connectionList.find(c => c.name === name || c.id === name)
	if (!connection) throw new Error(`No connection named "${name}".`)
	const connectionType = connectionTypes.find(t => t.id === connection.typeId)
	const type = connectionType?.presets?.find(p => p.id === connection.presetId)?.name ?? connectionType?.name ?? connection.typeId
	const resource = template.resources.find(r => r.key === key)
	if (!resource) throw new Error(`The template has no resource "${key}".`)
	configuration.push({ label: resource.name, value: type })
	configuration.push(...connectionModels(connection.settings, connection.typeId))
	connectionName[connection.id] = type
	resources[key] = { id: connection.id }
}
for (const resource of template.resources) {
	if (resource.type === 'connection' && !resources[resource.key]) throw new Error(`Pass --connection ${resource.key}=<connection name>.`)
	if (resource.type !== 'connection') resources[resource.key] = { create: true }
}
const inputs = Object.fromEntries(Object.entries(pairs(args.set)).map(([k, v]) => {
	const input = template.inputs?.find(i => i.key === k)
	if (!input) throw new Error(`The template has no input "${k}".`)
	return [k, input.type === 'number' ? Number(v) : input.type === 'boolean' ? v === 'true' : v]
}))
for (const input of template.inputs ?? []) {
	const value = inputs[input.key] ?? input.default
	if (value !== undefined && value !== null) configuration.push({ label: input.name, value: typeof value === 'boolean' ? (value ? 'Yes' : 'No') : String(input.options?.find(o => o.value === value)?.label ?? value) })
}
for (const [label, value] of Object.entries(pairs(args.note))) configuration.push({ label, value })

// Everything a capture makes goes here first, and replaces the example only once all of it succeeded.
const staging = mkdtempSync(join(tmpdir(), 'avenvail-capture-'))
const shotFile = /^(after(-dark)?|search(-dark)?|before)\.webp$/

/**
 * The file's details panel in Avenvail after the run, as after.webp (and after-dark.webp in the dark theme), plus the
 * optional search, all listed in assets.json.
 */
async function screenshot(file, output) {
	const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
	try {
		for (const theme of ['light', 'dark']) await screenshotTheme(browser, theme, file, output)
	}
	finally {
		await browser.close()
	}
}

/** Moves the new screenshots, assets.json and result.json into example/, and removes screenshots this capture didn't take. */
function replaceExample(result) {
	const made = readdirSync(staging)
	for (const old of readdirSync(exampleDir).filter(f => shotFile.test(f) && !made.includes(f))) {
		unlinkSync(join(exampleDir, old))
		delete assets[old]
	}
	for (const f of made) copyFileSync(join(staging, f), join(exampleDir, f))
	writeFileSync(join(exampleDir, 'assets.json'), `${JSON.stringify(assets, null, '\t')}\n`)
	writeFileSync(join(exampleDir, 'result.json'), `${JSON.stringify(result, null, '\t')}\n`)
}

async function screenshotTheme(browser, theme, file, output) {
	const suffix = theme === 'dark' ? '-dark' : ''
	const themeNote = theme === 'dark' ? ' in the dark theme' : ''
	const context = await browser.newContext({ baseURL: base, viewport: { width: 1440, height: 1600 }, deviceScaleFactor: 2, colorScheme: theme })
	await context.addInitScript(mode => localStorage.setItem('nuxt-color-mode', mode), theme)
	const page = await context.newPage()
	await page.goto('/login')
	await page.evaluate(async (body) => {
		const res = await fetch('/api/v1/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Avenvail-Request': '1' }, body })
		if (!res.ok) throw new Error(`Sign-in for the screenshot failed: ${res.status}`)
	}, JSON.stringify({ userName: args.user, password }))
	if (output.quarantined) {
		await quarantineShot(page, suffix, themeNote)
		await context.close()
		return
	}
	await page.goto(file.folderId ? `/?folder=${file.folderId}&file=${file.id}` : `/?file=${file.id}`)
	await page.waitForLoadState('networkidle')
	await page.evaluate(() => document.fonts.ready)
	const inspector = page.locator('[id*="inspector"]').first()
	await inspector.waitFor()
	await page.waitForTimeout(800)
	if (output.properties) {
		await propertiesShot(page, inspector, file, suffix, themeNote)
		await context.close()
		return
	}
	if (output.transcript && !output.tags && !output.fields && !output.attachments) {
		await transcriptShot(page, inspector, suffix, themeNote)
		await searchShot(page, file, suffix, themeNote)
		await context.close()
		return
	}
	await inspector.evaluate((el, { keep, rows }) => {
		const panel = el.querySelector('[data-testid="file-overview"]')
		el.querySelector('[data-testid="file-tabs"] [role="tablist"]')?.style.setProperty('display', 'none')
		for (const child of panel?.children ?? []) {
			if (child.tagName === 'DL' && rows.length) {
				for (const dt of child.querySelectorAll('dt')) {
					if (!rows.includes(dt.textContent.trim())) dt.style.display = dt.nextElementSibling.style.display = 'none'
				}
				continue
			}
			if (!child.querySelector('[data-testid$="-toggle"]')) child.style.display = 'none'
		}
		for (const name of ['shares', 'tags', 'fields', 'attachments']) {
			const toggle = el.querySelector(`[data-testid="section-${name}-toggle"]`)
			if (!toggle) continue
			if (!keep.includes(name)) toggle.parentElement.style.display = 'none'
			else if (toggle.getAttribute('aria-expanded') !== 'true') toggle.click()
		}
	}, {
		keep: [output.shared && 'shares', output.tags && 'tags', output.fields && 'fields', output.attachments && 'attachments'].filter(Boolean),
		rows: [output.folder && 'Folder', output.size && 'Size'].filter(Boolean),
	})
	// Share links show the stand-in origin that result.json uses, not the throwaway instance's.
	await inspector.evaluate((el, { from, to }) => {
		const walker = document.createTreeWalker(el, NodeFilter.SHOW_TEXT)
		for (let node = walker.nextNode(); node; node = walker.nextNode()) node.textContent = node.textContent.replaceAll(from, to)
		for (const input of el.querySelectorAll('input')) input.value = input.value.replaceAll(from, to)
	}, { from: base, to: 'https://files.example.com' })
	await page.waitForTimeout(300)
	const box = await inspector.boundingBox()
	const bottom = await inspector.evaluate((el) => {
		const top = el.getBoundingClientRect().top
		const body = el.querySelector('[data-testid="file-overview"]')
		const shown = [el.querySelector('[data-testid="file-detail-preview"]'), ...body?.children ?? []].filter(c => c && c.getBoundingClientRect().height > 0)
		return Math.max(...shown.map(c => c.getBoundingClientRect().bottom)) - top
	})
	const png = await page.screenshot({ clip: { x: box.x, y: box.y, width: box.width, height: Math.min(box.height, bottom + 16) } })
	await sharp(png).webp({ quality: 90 }).toFile(join(staging, `after${suffix}.webp`))
	assets[`after${suffix}.webp`] = { source: `A screenshot of the file in Avenvail after the run${themeNote}, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
	await searchShot(page, file, suffix, themeNote)
	await context.close()
}

/** A library search for --search that finds the file, as search.webp. */
async function searchShot(page, file, suffix, themeNote) {
	if (!args.search) return
	await page.setViewportSize({ width: 1280, height: 640 })
	// The search index can trail the run by a few seconds.
	for (let attempt = 1; ; attempt++) {
		await page.goto(`/?q=${encodeURIComponent(args.search)}`)
		await page.waitForLoadState('networkidle')
		if (await page.locator(`[data-file-id="${file.id}"]`).first().waitFor({ timeout: 5000 }).then(() => true, () => false)) break
		if (attempt === 6) throw new Error(`Searching for "${args.search}" didn't find ${file.name}.`)
	}
	await page.getByRole('button', { name: 'Hide folders' }).first().click().catch(() => {})
	await page.getByRole('button', { name: 'List view' }).first().click().catch(() => {})
	await page.waitForTimeout(800)
	const heading = await page.getByRole('heading', { name: 'All files' }).first().boundingBox()
	const row = await page.locator(`[data-file-id="${file.id}"]`).last().boundingBox()
	const left = Math.max(0, heading.x - 32)
	const clip = { x: left, y: heading.y - 32, width: 1280 - left, height: row.y + row.height + 48 - (heading.y - 32) }
	await sharp(await page.screenshot({ clip })).webp({ quality: 90 }).toFile(join(staging, `search${suffix}.webp`))
	assets[`search${suffix}.webp`] = { source: `A screenshot of a library search for "${args.search}" in Avenvail after the run${themeNote}, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
}

/** The file's Transcript tab, as after.webp, for runs whose result is the transcript and files saved from it. */
async function transcriptShot(page, inspector, suffix, themeNote) {
	await inspector.getByRole('tab', { name: 'Transcript' }).click()
	const transcript = inspector.getByTestId('transcript')
	await transcript.waitFor()
	await page.waitForTimeout(500)
	const box = await inspector.boundingBox()
	const bottom = await transcript.evaluate(el => Math.max(...[...el.querySelectorAll('*')].filter(c => !c.children.length && c.textContent.trim() && c.getBoundingClientRect().height > 0).map(c => c.getBoundingClientRect().bottom)))
	const png = await page.screenshot({ clip: { x: box.x, y: box.y, width: box.width, height: Math.min(box.height, bottom - box.y + 16) } })
	await sharp(png).webp({ quality: 90 }).toFile(join(staging, `after${suffix}.webp`))
	assets[`after${suffix}.webp`] = { source: `A screenshot of the file's transcript in Avenvail after the run${themeNote}, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
}

/** The preview and Properties tab of a video or animation the run made or changed, as after.webp. */
async function propertiesShot(page, inspector, file, suffix, themeNote) {
	const kind = file.mimeType.startsWith('video/') ? 'video' : 'animation'
	await inspector.getByRole('tab', { name: 'Properties' }).click()
	const properties = inspector.getByTestId('file-properties')
	await properties.waitFor()
	await page.waitForTimeout(800)
	const box = await inspector.boundingBox()
	const bottom = await properties.evaluate(el => el.getBoundingClientRect().bottom)
	const png = await page.screenshot({ clip: { x: box.x, y: box.y, width: box.width, height: Math.min(box.height, bottom - box.y + 16) } })
	await sharp(png).webp({ quality: 90 }).toFile(join(staging, `after${suffix}.webp`))
	assets[`after${suffix}.webp`] = { source: `A screenshot of the ${kind}'s preview and properties in Avenvail after the run${themeNote}, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
}

/** The Quarantine page with the held upload, as after.webp. */
async function quarantineShot(page, suffix, themeNote) {
	await page.setViewportSize({ width: 1280, height: 720 })
	await page.goto('/automations/quarantine')
	const list = page.getByTestId('quarantine')
	await page.getByTestId('quarantine-row').first().waitFor()
	await page.waitForLoadState('networkidle')
	await page.evaluate(() => document.fonts.ready)
	await page.waitForTimeout(500)
	const png = await list.screenshot()
	await sharp(png).webp({ quality: 90 }).toFile(join(staging, `after${suffix}.webp`))
	assets[`after${suffix}.webp`] = { source: `A screenshot of the Quarantine page in Avenvail after the run${themeNote}, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
}

/** Long text cut at a line break near 1,500 characters, so example pages stay readable. */
function excerpt(text) {
	if (text.length <= 1500) return text
	const cut = text.lastIndexOf('\n', 1500)
	return `${text.slice(0, cut > 1000 ? cut : 1500).trimEnd()}\n…`
}

const codecs = { h264: 'H.264', hevc: 'H.265', av1: 'AV1', vp9: 'VP9', gif: 'GIF', webp: 'WebP' }
const containers = { 'video/mp4': 'MP4', 'video/quicktime': 'MOV', 'video/webm': 'WebM', 'video/x-matroska': 'MKV', 'image/gif': 'GIF', 'image/webp': 'WebP' }
const locationTag = /location/i

/** A video or animation read with ffprobe: what it is ("MP4, H.265, 1080 × 1920, 4 s, 412 KB") and its metadata tag names. */
function probe(path, type) {
	let info
	try {
		info = JSON.parse(execFileSync('ffprobe', ['-v', 'error', '-show_format', '-show_streams', '-of', 'json', path], { encoding: 'utf8' }))
	}
	catch (e) {
		throw new Error(`ffprobe couldn't read ${path}. Video examples need ffmpeg installed.`, { cause: e })
	}
	const video = info.streams.find(s => s.codec_type === 'video')
	const rotated = Math.abs(Number(video?.side_data_list?.find(d => d.rotation !== undefined)?.rotation ?? video?.tags?.rotate ?? 0)) % 180 === 90
	const [w, h] = rotated ? [video?.height, video?.width] : [video?.width, video?.height]
	const seconds = Number(info.format.duration)
	const animation = type.startsWith('image/')
	const parts = [
		containers[type] ?? type,
		!animation && video && (codecs[video.codec_name] ?? video.codec_name.toUpperCase()),
		w && h && `${w} × ${h}`,
		Number.isFinite(seconds) && seconds > 0 && `${Math.round(seconds)} s`,
		size(Number(info.format.size)),
	]
	const tags = [info.format.tags, ...info.streams.map(s => s.tags)].flatMap(t => Object.keys(t ?? {}))
	return { details: parts.filter(Boolean).join(', '), tags }
}

function size(n) {
	return n < 1024 * 1024 ? `${Math.round(n / 1024)} KB` : `${(n / 1024 / 1024).toFixed(1)} MB`
}

/** Downloads a file the run saved and probes it, once the media worker has looked at it. */
async function probeSaved(id, type) {
	const local = join(tmpdir(), `avenvail-probe-${id}`)
	const res = await fetch(`${base}/api/v1/files/${id}/content`, { headers: { 'Cookie': cookie, 'X-Avenvail-Request': '1' } })
	if (!res.ok) throw new Error(`GET content of ${id}: ${res.status}`)
	writeFileSync(local, Buffer.from(await res.arrayBuffer()))
	try {
		return probe(local, type)
	}
	finally {
		unlinkSync(local)
	}
}

/** Video types every browser plays in a video element. */
const playable = ['video/mp4', 'video/webm']

const isMedia = type => type.startsWith('video/') || type === 'image/gif' || type === 'image/webp'

/**
 * The file once its media details are in and no processor is still queued on it (the poster is a job of its own, often
 * done after the details), so the screenshot doesn't show them pending.
 */
async function processed(id) {
	for (let attempt = 0; ; attempt++) {
		const made = await call('GET', `/api/v1/files/${id}`)
		const details = made.mimeType.startsWith('video/') ? made.media?.videoCodec : made.width
		if (!isMedia(made.mimeType) || (details && !made.processing.some(p => p.state === 'queued'))) return made
		if (attempt === 60) throw new Error(`${made.name} is still being processed after 2 minutes. Is the media worker running?`)
		await new Promise(r => setTimeout(r, 2000))
	}
}

let failing
if (args['fails-in']) {
	const intake = JSON.parse(readFileSync(resolve(dir, '..', args['fails-in'], 'template.json'), 'utf8'))
	if (intake.definition.kind !== 'intake') throw new Error(`${args['fails-in']} isn't an upload (intake) template.`)
	failing = await call('POST', '/api/v1/workflows/import', { name: intake.name, template: intake, resources: {}, inputs: {} })
	await call('POST', `/api/v1/workflows/${failing.id}/publish`)
	await call('POST', `/api/v1/workflows/${failing.id}/enable`)
}

const workflow = await call('POST', '/api/v1/workflows/import', { name: template.name, template, resources, inputs })
await call('POST', `/api/v1/workflows/${workflow.id}/publish`)
await call('POST', `/api/v1/workflows/${workflow.id}/enable`)

let run
let uploadedId
const savedIds = []
try {
	const form = new FormData()
	const bytes = readFileSync(join(exampleDir, args.file))
	form.append('file', new Blob([bytes], { type: mimeType }), args.name)
	const query = new URLSearchParams()
	if (args.paste) query.set('origin', 'paste')
	if (args.folder) {
		const folder = (await call('GET', '/api/v1/folders')).items.find(f => f.name === args.folder)
		if (!folder) throw new Error(`No folder named "${args.folder}".`)
		query.set('folderId', folder.id)
	}
	const uploaded = await call('POST', `/api/v1/uploads${query.size ? `?${query}` : ''}`, form)
	uploadedId = uploaded.id
	if (args.tag) await call('POST', `/api/v1/files/${uploaded.id}/tags`, { name: args.tag })
	if (args.field) {
		const [label, value] = [args.field.slice(0, args.field.indexOf('=')), args.field.slice(args.field.indexOf('=') + 1)]
		const fields = await call('GET', '/api/v1/fields')
		const field = (fields.items ?? fields).find(f => f.label === label)
		if (!field) throw new Error(`No field named "${label}".`)
		await call('PUT', `/api/v1/files/${uploaded.id}/fields/${field.id}`, { value })
	}
	const end = Date.now() + 10 * 60_000
	while (Date.now() < end) {
		// Upload quarantined runs have no file; this workflow is new, so its first run is the one.
		run = (await call('GET', `/api/v1/workflows/${workflow.id}/runs`)).items.find(r => failing ? !r.test : r.subjectFileId === uploaded.id)
		if (run?.completedAt) break
		await new Promise(r => setTimeout(r, 2000))
	}
	if (!run?.completedAt) throw new Error('The run didn\'t finish within 10 minutes.')
	if (run.state !== 'succeeded') throw new Error(`The run ended ${run.state}: ${run.errorMessage ?? run.errorCode ?? ''}`)

	const detail = await call('GET', `/api/v1/workflow-runs/${run.id}`)
	const held = failing && (await call('GET', '/api/v1/quarantine')).find(q => q.fileId === uploaded.id)
	if (failing && !held) throw new Error('The upload isn\'t in quarantine.')
	const file = held ? { name: args.name, folderId: null, tags: [], fields: [], attachments: [], size: bytes.length } : await call('GET', `/api/v1/files/${uploaded.id}`)
	const folders = (await call('GET', '/api/v1/folders')).items
	const path = (id) => {
		const parts = []
		for (let f = folders.find(x => x.id === id); f; f = folders.find(x => x.id === f.parentId)) parts.unshift(f.name)
		return parts.join('/')
	}
	const output = {}
	if (file.name !== args.name) output.name = file.name
	if (file.folderId && path(file.folderId) !== args.folder) output.folder = path(file.folderId)
	if (file.tags.length) output.tags = file.tags.map(t => t.name).filter(t => t !== args.tag)
	if (!output.tags?.length) delete output.tags
	if (file.size !== bytes.length) output.size = { before: bytes.length, after: file.size }
	const inputProbe = mimeType.startsWith('video/') && probe(join(exampleDir, args.file), mimeType)
	if (inputProbe && file.size !== bytes.length) {
		await processed(file.id)
		// Only what changed, such as "H.264, 3840 × 2160" to "H.265, 1920 × 1080": the size has its own row.
		const before = inputProbe.details.split(', ').slice(0, -1)
		const after = (await probeSaved(file.id, file.mimeType)).details.split(', ').slice(0, -1)
		const changed = { before: before.filter(p => !after.includes(p)).join(', '), after: after.filter(p => !before.includes(p)).join(', ') }
		if (changed.before && changed.after) output.video = changed
	}
	const startField = args.field?.slice(0, args.field.indexOf('='))
	const fields = file.fields.filter(f => f.label !== startField)
	if (fields.length) output.fields = fields.map(f => ({ name: f.label, value: typeof f.value === 'string' ? f.value : JSON.stringify(f.value) }))
	// Only what the run added, not text Avenvail extracts from every document on its own.
	const added = detail.history.filter(h => /\.add-attachment@/.test(h.nodeType)).map(h => h.settings?.name)
	const attachments = file.attachments.filter(a => (a.kind === 'text' || a.kind === 'markdown') && added.includes(a.name))
	if (attachments.length) {
		output.attachments = []
		for (const a of attachments) output.attachments.push({ name: a.name, text: (await call('GET', `/api/v1/files/${file.id}/attachments/${a.id}/content`, undefined, true)).trim() })
	}
	const transcribed = detail.history.find(h => /\.transcription\.transcribe@/.test(h.nodeType) && h.state === 'succeeded' && h.outputs?.characters)
	if (transcribed) {
		output.transcript = {
			language: transcribed.outputs.language ?? 'unknown',
			text: excerpt((await call('GET', `/api/v1/files/${file.id}/transcript.txt`, undefined, true)).trim()),
		}
	}
	const saved = detail.history.filter(h => /\.(save-subtitles|core\.save-file)@/.test(h.nodeType) && h.state === 'succeeded' && h.outputs?.file?.id && h.outputs.file.id !== file.id)
	const savedFiles = []
	for (const h of saved) {
		savedIds.push(h.outputs.file.id)
		const made = await processed(h.outputs.file.id)
		savedFiles.push(made)
		output.files ??= []
		if (!isMedia(made.mimeType)) {
			output.files.push({ name: made.name, text: excerpt((await call('GET', `/api/v1/files/${made.id}/content`, undefined, true)).trim()) })
			continue
		}
		const { details, tags } = await probeSaved(made.id, made.mimeType)
		const dropped = inputProbe && inputProbe.tags.some(t => locationTag.test(t)) && !tags.some(t => locationTag.test(t))
		output.files.push({ name: made.name, ...(made.folderId && { folder: path(made.folderId) }), details: dropped ? `${details}, no location` : details })
	}
	const copies = detail.history.filter(h => /\.(s3|webdav)\.(copy|move)@|\.paperless\.send@|\.immich\.upload@/.test(h.nodeType) && h.state === 'succeeded')
	if (copies.length) {
		output.sent = copies.map(h => ({
			to: connectionName[h.settings?.connection?.id] ?? h.nodeType,
			where: h.outputs?.key ?? (h.outputs?.documentId ? `Document ${h.outputs.documentId}` : h.outputs?.albumId && h.settings?.album ? `Album “${h.settings.album}”` : h.outputs?.assetId ? 'Photo added' : 'Sent'),
		}))
	}
	const sent = detail.history.filter(h => /\.(core\.notify|email\.send|core\.post-file)@/.test(h.nodeType) && h.state === 'succeeded')
	if (sent.length) {
		output.messages = sent.map(h => ({
			to: connectionName[h.settings?.connection?.id] ?? h.nodeType,
			text: [h.settings?.title, h.settings?.subject, h.settings?.text, h.settings?.caption].filter(v => typeof v === 'string' && v).join('\n'),
			...((/\.post-file@/.test(h.nodeType) || h.settings?.attachment) && { attachment: file.name }),
			...(typeof h.settings?.link === 'string' && /^https?:\/\//.test(h.settings.link) && { link: exampleLink(h.settings.link) }),
		}))
	}
	if (held) output.quarantined = { workflow: held.workflowName, error: (await call('GET', `/api/v1/workflow-runs/${held.runId}`)).history.find(h => h.state === 'failed')?.errorMessage ?? held.errorMessage }
	for (const h of detail.history) {
		if (typeof h.settings?.model === 'string' && h.settings.model) configuration.push({ label: `Model for ${h.stepId}`, value: h.settings.model })
	}

	const result = {
		avenvail: instance.version,
		date: new Date().toISOString().slice(0, 10),
		configuration,
		input: { file: args.file, name: args.name, type: mimeType, ...(args.paste && { paste: true }), ...(args.tag && { tag: args.tag }), ...(args.field && { field: args.field }), ...(args.folder && { folder: args.folder }), ...(failing && { failedIn: failing.name }) },
		output,
		screenshot: 'after.webp',
		...(args.search ? { search: { query: args.search, screenshot: 'search.webp' } } : {}),
		hashes: { template: templateHash(template), input: fileHash(join(exampleDir, args.file)) },
	}
	const problem = outputProblem(output)
	if (problem) throw new Error(`The run succeeded but left nothing to show: ${problem}`)
	const term = args.search?.replace(/^[\w-]+:/, '').replace(/^"|"$/g, '').toLowerCase()
	if (term && !JSON.stringify(output).toLowerCase().includes(term)) {
		console.error(JSON.stringify(output, null, 2))
		throw new Error(`This run's output (above) doesn't mention "${term}", so searching for "${args.search}" won't find it. Pick a word from it and pass it with --search.`)
	}
	const shown = savedFiles.find(f => isMedia(f.mimeType)) && !output.tags && !output.fields && !output.attachments && !output.transcript
		? savedFiles.find(f => isMedia(f.mimeType))
		: file
	// A shared copy shows its folder and share link; other new or changed videos show what they are.
	const shared = shown !== file && output.messages?.some(m => m.link)
	if (shown !== file) result.shown = shown.name
	if (inputProbe && !playable.includes(mimeType) && !held) {
		// Browsers can't all play a QuickTime or Matroska video, so the page shows Avenvail's poster of it instead.
		const original = await processed(uploaded.id)
		if (!original.thumbnailUrl) throw new Error(`${args.name} has no poster in Avenvail, and browsers can't all play ${mimeType}.`)
		await sharp(await call('GET', original.thumbnailUrl, undefined, 'bytes')).webp({ quality: 90 }).toFile(join(staging, 'before.webp'))
		assets['before.webp'] = { source: `Avenvail's poster of ${args.name}, the first frame, taken by pnpm capture-example.`, author: 'Avenvail contributors', license: 'CC0-1.0' }
		result.poster = 'before.webp'
	}
	await screenshot(shown, { ...output, ...(shared ? { folder: true, shared } : { properties: shown !== file || !!output.video }) })
	result.hashes.screenshots = Object.fromEntries(readdirSync(staging).sort().map(f => [f, fileHash(join(staging, f))]))
	replaceExample(result)
	console.log(`Saved workflow-library/${slug}/example/result.json from run ${run.id}:`)
	console.log(JSON.stringify(output, null, 2))
}
finally {
	rmSync(staging, { recursive: true, force: true })
	await call('POST', `/api/v1/workflows/${workflow.id}/disable`, { cancelRuns: false }).catch(() => {})
	if (failing) await call('POST', `/api/v1/workflows/${failing.id}/disable`, { cancelRuns: false }).catch(() => {})
	// Trashed, so the next capture's search and duplicate notes don't show it.
	if (uploadedId) await call('DELETE', failing ? `/api/v1/quarantine/${uploadedId}` : `/api/v1/files/${uploadedId}`).catch(() => {})
	for (const id of savedIds) await call('DELETE', `/api/v1/files/${id}`).catch(() => {})
}
