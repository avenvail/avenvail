#!/usr/bin/env node
// Seeds a throwaway Avenvail instance with demo data, runs real workflows and saves the website screenshots.
// Usage: pnpm screenshots [--keep]   (--keep leaves the containers running; --reuse shoots a kept instance again without seeding)
// Optional live AI run: set SHOTS_AI_CONNECTION to a connection create request as JSON.
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'
import sharp from 'sharp'
import { samples } from '../screenshots/samples.mjs'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const shotsDir = join(root, 'screenshots')
const cacheDir = join(shotsDir, '.cache')
const outDir = join(root, 'public', 'screenshots')
const local = 'http://localhost:8090'
const base = 'http://files.home.arpa'
const launch = { ...(process.env.CHROMIUM_PATH && { executablePath: process.env.CHROMIUM_PATH }), args: ['--host-resolver-rules=MAP files.home.arpa:80 127.0.0.1:8090'] }
const user = { userName: 'maya', password: 'website screenshots password' }
const reuse = process.argv.includes('--reuse')
const keep = reuse || process.argv.includes('--keep')
const ai = process.env.SHOTS_AI_CONNECTION ? JSON.parse(process.env.SHOTS_AI_CONNECTION) : null
const photos = JSON.parse(readFileSync(join(shotsDir, 'photos.json'), 'utf8'))

function compose(...args) {
	execFileSync('docker', ['compose', '-f', join(shotsDir, 'compose.yaml'), ...args], { stdio: 'inherit' })
}

async function waitFor(check, what, timeoutMs = 120_000) {
	const end = Date.now() + timeoutMs
	while (Date.now() < end) {
		if (await check().catch(() => false)) return
		await new Promise(r => setTimeout(r, 1000))
	}
	throw new Error(`Timed out waiting for ${what}`)
}

async function photo(entry) {
	const path = join(cacheDir, 'photos', entry.file)
	if (!existsSync(path)) {
		mkdirSync(dirname(path), { recursive: true })
		const res = await fetch(entry.download, { headers: { 'User-Agent': 'AvenvailWebsiteScreenshots/1.0 (https://github.com/avenvail/avenvail)' } })
		if (!res.ok) throw new Error(`${entry.file}: ${res.status} from ${entry.download}`)
		writeFileSync(path, Buffer.from(await res.arrayBuffer()))
	}
	const buffer = readFileSync(path)
	const hash = createHash('sha256').update(buffer).digest('hex')
	if (![entry.sha256].flat().includes(hash)) throw new Error(`${entry.file}: checksum ${hash} does not match photos.json`)
	return buffer
}

async function render(browser, sample) {
	const page = await browser.newPage({ viewport: { width: sample.size?.[0] ?? 900, height: sample.size?.[1] ?? 1200 } })
	await page.setContent(sample.html ?? sample.pdf)
	const buffer = sample.pdf ? await page.pdf({ format: 'A4' }) : await page.screenshot({ type: 'png' })
	await page.close()
	return buffer
}

function api(request) {
	const headers = { 'Origin': base, 'X-Avenvail-Request': '1' }
	const call = async (method, path, data, options = {}) => {
		const res = await request.fetch(local + path, { method, headers, data, ...options })
		if (!res.ok()) throw new Error(`${method} ${path}: ${res.status()} ${await res.text()}`)
		return res.status() === 204 ? null : res.json()
	}
	return {
		get: path => call('GET', path),
		post: (path, data) => call('POST', path, data),
		put: (path, data) => call('PUT', path, data),
		upload: (folderId, name, mimeType, buffer) => call('POST', `/api/v1/uploads${folderId ? `?folderId=${folderId}` : ''}`, undefined, { multipart: { file: { name, mimeType, buffer } } }),
	}
}

const ref = path => ({ ref: path })

const editorLayout = {
	'trigger': { x: 0, y: 42 },
	'is-screenshot': { x: 280, y: 42 },
	'rename': { x: 560, y: 0 },
	'other': { x: 560, y: 84 },
	'move': { x: 840, y: 0 },
}
const editorZoom = 1.24
const showcase = [
	'Screenshot 2026-11-28 at 09.14.52.png',
	'receipt-greenway-hardware.png',
	'Chateau Frontenac at dusk.jpg',
	'poster-night-market.png',
	'Garden plan 2027.pdf',
	'Screenshot 2026-11-29 at 18.40.07.png',
	'specimen-serif-display.png',
	'Dog on the pier.jpg',
	'receipt-north-street-market.png',
	'palette-pine-and-clay.png',
	'Screenshot 2026-11-30 at 21.02.33.png',
	'Tea with lemon.jpg',
]

async function seed(browser, request) {
	const a = api(request)
	await a.post('/api/v1/setup', { bootstrapSecret: 'website-screenshots-bootstrap-secret', ...user })
	await a.post('/api/v1/auth/login', user)

	const folders = {}
	for (const name of ['Photos', 'Screenshots', 'Receipts', 'Design inspiration', 'Documents']) {
		folders[name] = (await a.post('/api/v1/folders', { name })).id
	}
	const fields = {}
	for (const [key, label, type] of [['merchant', 'Merchant', 'text'], ['receipt-date', 'Receipt date', 'date'], ['total', 'Total', 'number']]) {
		fields[key] = (await a.post('/api/v1/fields', { key, label, type, searchable: true })).id
	}

	const ocr = await a.post('/api/v1/connections', { typeId: 'avenvail.ocr.worker', presetId: 'avenvail-ocr', name: 'Avenvail OCR', settings: { url: 'http://avenvail-ocr:8080', apiKey: 'website-screenshots-ocr-token' } })
	const nas = await a.post('/api/v1/connections', { typeId: 'avenvail.webdav.server', name: 'Home NAS', settings: { url: 'http://webdav:8080/', username: 'photos', password: 'website-screenshots' } })

	const workflows = {}
	async function publish(name, definition, layout) {
		const created = await a.post('/api/v1/workflows', { name, definition })
		if (layout) await a.put(`/api/v1/workflows/${created.id}/draft`, { definition, layout })
		await a.post(`/api/v1/workflows/${created.id}/publish`)
		await a.post(`/api/v1/workflows/${created.id}/enable`)
		workflows[name] = created.id
	}

	const organize = () => publish('Organize screenshots', {
		schemaVersion: 2,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { mimeTypes: ['image/png'] } },
		steps: [
			{ id: 'is-screenshot', type: 'avenvail.core.condition@1', settings: { match: 'all', rules: [{ value: ref('trigger.file.name'), operator: 'starts-with', operand: 'Screenshot' }] } },
			{ id: 'rename', type: 'avenvail.core.rename@1', settings: { name: { template: 'screenshot {{ trigger.file.createdAt | date: \'yyyy-MM-dd HHmmss\' }}' }, keepExtension: true } },
			{ id: 'move', type: 'avenvail.core.move-to-folder@1', settings: { folder: { id: folders.Screenshots }, createPath: { template: '{{ trigger.file.createdAt | date: \'yyyy-MM\' }}' } } },
			{ id: 'other', type: 'avenvail.core.add-tags@1', settings: { names: ['to sort'] } },
		],
		edges: [
			{ from: 'trigger', to: 'is-screenshot' },
			{ from: 'is-screenshot', port: 'true', to: 'rename' },
			{ from: 'is-screenshot', port: 'false', to: 'other' },
			{ from: 'rename', to: 'move' },
		],
	}, { positions: editorLayout })

	await publish('Back up photos', {
		schemaVersion: 2,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { mimeTypes: ['image/jpeg'], folder: { id: folders.Photos } } },
		steps: [
			{ id: 'load', type: 'avenvail.core.load-content@1', settings: {} },
			{ id: 'compress', type: 'avenvail.images.compress@1', settings: { content: ref('steps.load.content'), quality: 82 } },
			{ id: 'strip', type: 'avenvail.images.strip-metadata@1', settings: { content: ref('steps.compress.content') } },
			{ id: 'copy', type: 'avenvail.webdav.copy@1', settings: { connection: { id: nas.id }, content: ref('steps.strip.content'), folder: { template: 'Photos/{{ trigger.file.createdAt | date: \'yyyy\' }}' } } },
		],
		edges: [
			{ from: 'trigger', to: 'load' },
			{ from: 'load', to: 'compress' },
			{ from: 'compress', to: 'strip' },
			{ from: 'strip', to: 'copy' },
		],
	})

	const searchable = await a.post('/api/v1/workflows/import', { templateId: 'avenvail.ocr.searchable-images', resources: { ocr: { id: ocr.id } } })
	await a.post(`/api/v1/workflows/${searchable.id}/publish`)
	await a.post(`/api/v1/workflows/${searchable.id}/enable`)
	workflows['Make images searchable'] = searchable.id

	if (ai) {
		const connection = await a.post('/api/v1/connections', ai)
		const receipts = await a.post('/api/v1/workflows/import', {
			templateId: 'avenvail.ai.receipts',
			resources: { ai: { id: connection.id }, merchant: { id: fields.merchant }, date: { id: fields['receipt-date'] }, total: { id: fields.total }, receipts: { id: folders.Receipts } },
		})
		await a.post(`/api/v1/workflows/${receipts.id}/publish`)
		await a.post(`/api/v1/workflows/${receipts.id}/enable`)
		workflows['Extract receipt details'] = receipts.id
	}

	const files = {}
	const tagged = async (file, tags) => {
		for (const name of tags) await a.post(`/api/v1/files/${file.id}/tags`, { name })
	}
	const uploadPhoto = async (entry) => {
		const file = await a.upload(folders.Photos, entry.name, 'image/jpeg', await photo(entry))
		await tagged(file, entry.tags)
		return file
	}
	const uploadSample = async (sample) => {
		const buffer = await render(browser, sample)
		const isReceipt = !!sample.fields
		const folder = sample.folder && !(isReceipt && ai) ? folders[sample.folder] : null
		const file = await a.upload(folder, sample.name, sample.pdf ? 'application/pdf' : 'image/png', buffer)
		await tagged(file, sample.tags)
		if (isReceipt && !ai) {
			for (const [key, value] of Object.entries(sample.fields)) await a.put(`/api/v1/files/${file.id}/fields/${fields[key]}`, { value })
		}
		return file
	}

	// "All files" lists the newest first, so the showcase is uploaded last, oldest of it first.
	const entries = [...photos.map(item => ({ item, photo: true })), ...samples.map(item => ({ item }))]
	const order = [...showcase].reverse().map(name => entries.find(entry => entry.item.name === name))
	const uploads = [...entries.filter(entry => !order.includes(entry)), ...order]
	let organizing = false
	for (const { item, photo } of uploads) {
		const isScreenshot = item.name.startsWith('Screenshot')
		if (isScreenshot !== organizing) {
			await settled()
			if (!workflows['Organize screenshots']) await organize()
			else await a.post(`/api/v1/workflows/${workflows['Organize screenshots']}/${isScreenshot ? 'enable' : 'disable'}`, isScreenshot ? undefined : { cancelRuns: false })
			organizing = isScreenshot
		}
		files[item.name] = await (photo ? uploadPhoto(item) : uploadSample(item))
	}
	await settled()
	if (!organizing) await a.post(`/api/v1/workflows/${workflows['Organize screenshots']}/enable`)

	const shares = []
	const inDays = days => new Date(Date.now() + days * 86_400_000).toISOString()
	for (const [name, options] of [
		['Chateau Frontenac at dusk.jpg', { expiresAt: null }],
		['poster-night-market.png', { expiresAt: null, name: 'Market flyer' }],
		['poster-night-market.png', { expiresAt: inDays(7), name: 'Print shop', password: 'website screenshots share', maxDownloads: 3 }],
		['Garden plan 2027.pdf', { expiresAt: inDays(14), password: 'website screenshots share' }],
		['Dog on the pier.jpg', { expiresAt: inDays(30), name: 'Family' }],
	]) {
		if (!files[name]) continue
		shares.push({ ...(await a.post(`/api/v1/files/${files[name].id}/shares`, options)), fileName: name })
	}
	const backupRun = (await a.get(`/api/v1/workflows/${workflows['Back up photos']}/runs`)).items[0].id
	return { folders, files, workflows, shares, backupRun }

	async function settled() {
		await new Promise(r => setTimeout(r, 3000))
		await waitFor(async () => {
			for (const id of Object.values(workflows)) {
				const { items } = await a.get(`/api/v1/workflows/${id}/runs`)
				if (items.some(run => !run.completedAt)) return false
			}
			return true
		}, 'workflow runs', 300_000)
	}
}

function crop(png, { x, y, width, height }) {
	const scale = 2
	return sharp(png).extract({ left: Math.round(x * scale), top: Math.round(y * scale), width: Math.round(width * scale), height: Math.round(height * scale) }).png().toBuffer()
}

async function save(name, theme, png) {
	mkdirSync(outDir, { recursive: true })
	const image = sharp(png)
	const { width } = await image.metadata()
	for (const [suffix, scale] of [['', 1], ['@2x', 2]]) {
		const resized = sharp(png).resize({ width: Math.round(width * scale / 2) })
		await resized.clone().avif({ quality: 60, effort: 6 }).toFile(join(outDir, `${name}-${theme}${suffix}.avif`))
		await resized.clone().webp({ quality: 82 }).toFile(join(outDir, `${name}-${theme}${suffix}.webp`))
	}
}

async function signIn(page) {
	await page.goto('/login')
	await page.evaluate(async (body) => {
		await fetch('/api/v1/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Avenvail-Request': '1' }, body })
	}, JSON.stringify(user))
}

async function shoot(browser, data, theme) {
	const desktop = await browser.newContext({ baseURL: base, viewport: { width: 1440, height: 900 }, deviceScaleFactor: 2, colorScheme: theme })
	await desktop.addInitScript(mode => localStorage.setItem('nuxt-color-mode', mode), theme)
	const page = await desktop.newPage()
	await signIn(page)
	const settle = async () => {
		await page.waitForLoadState('networkidle')
		await page.evaluate(() => document.fonts.ready)
		await page.waitForTimeout(400)
	}
	const receipt = data.files['receipt-greenway-hardware.png']

	await page.goto(`/?recursive=true&file=${receipt.id}`)
	await settle()
	await page.getByRole('button', { name: 'Hide folders' }).first().click()
	await settle()
	await page.evaluate(() => {
		const label = [...document.querySelectorAll('h3')].find(el => el.textContent.trim() === 'Files')
		let scroller = label?.parentElement
		while (scroller && !(scroller.scrollHeight > scroller.clientHeight && getComputedStyle(scroller).overflowY !== 'visible')) scroller = scroller.parentElement
		if (scroller) scroller.scrollTop += label.getBoundingClientRect().top - scroller.getBoundingClientRect().top - 16
	})
	await page.evaluate(() => {
		const label = [...document.querySelectorAll('[id*="inspector"] *')].find(el => el.childElementCount === 0 && el.textContent.trim() === 'Tags')
		let scroller = label?.parentElement
		while (scroller && !(scroller.scrollHeight > scroller.clientHeight && getComputedStyle(scroller).overflowY !== 'visible')) scroller = scroller.parentElement
		if (scroller) scroller.scrollTop += label.getBoundingClientRect().top - scroller.getBoundingClientRect().top - 260
	})
	await page.waitForTimeout(300)
	const library = await page.screenshot()
	await save('library', theme, library)
	if (theme === 'dark') await sharp(library).resize({ width: 1200 }).extract({ left: 0, top: 0, width: 1200, height: 630 }).png().toFile(join(root, 'public', 'og.png'))
	await page.getByRole('button', { name: 'Show folders' }).first().click()

	await page.goto(`/?folder=${data.folders.Receipts}&file=${receipt.id}`)
	await settle()
	await page.setViewportSize({ width: 1440, height: 1400 })
	await settle()
	const inspector = page.locator('[id*="inspector"]').first()
	await inspector.getByTestId('section-attachments-toggle').click()
	await page.waitForTimeout(300)
	const panel = await inspector.boundingBox()
	const top = await inspector.getByText('Tags', { exact: true }).first().boundingBox()
	const bottom = await inspector.getByText('OCR text', { exact: true }).first().locator('xpath=ancestor::*[contains(@class,"rounded")][1]').boundingBox()
	await save('inspector', theme, await page.screenshot({ clip: { x: panel.x, y: top.y - 20, width: panel.width, height: bottom.y + bottom.height + 24 - (top.y - 20) } }))
	await page.setViewportSize({ width: 1440, height: 900 })

	const searchClip = async () => {
		const heading = await page.getByRole('heading', { name: 'All files' }).first().boundingBox()
		const filters = await page.getByRole('button', { name: /^Filters/ }).first().boundingBox()
		const card = await page.getByText(/\.(png|jpe?g|pdf)$/).filter({ visible: true }).last().boundingBox()
		const x = heading.x - 24
		const y = heading.y - 24
		return { x, y, width: filters.x + filters.width + 32 - x, height: card.y + card.height + 48 - y }
	}
	await page.goto(`/?q=${encodeURIComponent('tag:receipts total>25')}`)
	await settle()
	await save('search', theme, await page.screenshot({ clip: await searchClip() }))

	await page.goto(`/?q=${encodeURIComponent('plum jam')}`)
	await settle()
	await save('search-ocr', theme, await page.screenshot({ clip: await searchClip() }))

	await page.setViewportSize({ width: 1440, height: 480 })
	const workflowId = data.workflows['Organize screenshots']
	await page.goto(`/automations/${workflowId}`)
	await settle()
	await page.getByRole('button', { name: /collapse sidebar/i }).first().click()
	await page.waitForTimeout(400)
	const canvas = await page.getByTestId('workflow-canvas').boundingBox()
	const xs = Object.values(editorLayout).map(p => p.x)
	const ys = Object.values(editorLayout).map(p => p.y)
	const graph = { width: Math.max(...xs) + 240, height: Math.max(...ys) + 60 }
	const view = {
		x: Math.round((canvas.width - graph.width * editorZoom) / 2),
		y: Math.round((canvas.height - graph.height * editorZoom) / 2),
		zoom: editorZoom,
	}
	await page.evaluate(([key, value]) => localStorage.setItem(key, JSON.stringify(value)), [`avenvail:workflow-viewport:${workflowId}`, view])
	await page.reload()
	await settle()
	const editor = await page.screenshot()
	await save('editor', theme, editor)
	const at = (x, y) => ({ x: canvas.x + view.x + x * editorZoom, y: canvas.y + view.y + y * editorZoom })
	const from = at(editorLayout['is-screenshot'].x, editorLayout.rename.y)
	const to = at(editorLayout.rename.x + 240, editorLayout.other.y + 60)
	await save('editor-small', theme, await crop(editor, { x: from.x - 20, y: from.y - 20, width: to.x - from.x + 40, height: to.y - from.y + 40 }))

	await page.setViewportSize({ width: 1024, height: 1600 })
	await page.goto(`/automations/runs/${data.backupRun}`)
	await settle()
	await page.getByRole('button', { name: /settings and outputs/i }).last().click()
	await settle()
	await page.addStyleTag({ content: 'pre { max-height: 9.5rem; overflow: hidden !important; }' })
	await page.waitForTimeout(200)
	const steps = await page.getByText('Steps', { exact: true }).first().boundingBox()
	const last = await page.getByRole('button', { name: /settings and outputs/i }).last().locator('xpath=ancestor::*[contains(@class,"rounded")][1]').boundingBox()
	const run = await page.screenshot({ clip: { x: 64, y: steps.y - 24, width: 960, height: last.y + last.height - steps.y + 48 } })
	await save('run', theme, run)
	await save('run-small', theme, await crop(run, { x: 0, y: 0, width: 440, height: 408 }))
	await page.setViewportSize({ width: 1440, height: 900 })
	await page.getByRole('button', { name: /expand sidebar/i }).first().click()

	await page.goto('/shares')
	await settle()
	await save('shares', theme, await page.screenshot())

	const share = data.shares.find(s => s.fileName.endsWith('.png') && !s.hasPassword) ?? data.shares[0]
	await page.goto(share.url)
	await settle()
	const card = await page.locator('img').filter({ visible: true }).last().evaluate((img) => {
		let el = img
		while (el.parentElement && el.parentElement.getBoundingClientRect().height < window.innerHeight * 0.95) el = el.parentElement
		const r = el.getBoundingClientRect()
		return { x: r.x, y: r.y, width: r.width, height: r.height }
	})
	await save('share-page', theme, await page.screenshot({ clip: { x: Math.max(0, card.x - 32), y: Math.max(0, card.y - 24), width: Math.min(1440, card.width + 64), height: Math.min(900, card.height + 48) } }))

	const mobile = await browser.newContext({ baseURL: base, viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, colorScheme: theme, isMobile: true, hasTouch: true })
	await mobile.addInitScript(mode => localStorage.setItem('nuxt-color-mode', mode), theme)
	const phone = await mobile.newPage()
	await signIn(phone)
	await phone.goto(`/?folder=${data.folders['Design inspiration']}`)
	await phone.waitForLoadState('networkidle')
	await phone.waitForTimeout(400)
	await save('mobile-library', theme, await phone.screenshot())
	await phone.goto('/?recursive=true')
	await phone.waitForLoadState('networkidle')
	await phone.evaluate(() => {
		const label = [...document.querySelectorAll('h3')].find(el => el.textContent.trim() === 'Files')
		if (!label) return
		let scroller = label?.parentElement
		while (scroller && !(scroller.scrollHeight > scroller.clientHeight && getComputedStyle(scroller).overflowY !== 'visible')) scroller = scroller.parentElement
		;(scroller ?? document.scrollingElement).scrollTop += label.getBoundingClientRect().top - 72
	})
	await phone.waitForTimeout(400)
	await save('library-small', theme, await phone.screenshot({ clip: { x: 0, y: 0, width: 390, height: 640 } }))

	await mobile.close()
	await desktop.close()
}

async function recover(request) {
	const a = api(request)
	await a.post('/api/v1/auth/login', user)
	const byName = items => Object.fromEntries(items.map(item => [item.name, item.id]))
	const folders = byName((await a.get('/api/v1/folders')).items.filter(folder => !folder.parentId))
	const files = Object.fromEntries((await a.get('/api/v1/files?pageSize=200')).items.map(file => [file.name, file]))
	const workflows = byName((await a.get('/api/v1/workflows')).items)
	const shares = (await a.get('/api/v1/shares')).items.map(share => ({ ...share, fileName: share.file.name }))
	const backupRun = (await a.get(`/api/v1/workflows/${workflows['Back up photos']}/runs`)).items[0].id
	return { folders, files, workflows, shares, backupRun }
}

if (!reuse) {
	compose('down', '--volumes', '--remove-orphans')
	compose('up', '--detach', '--wait')
}
try {
	await waitFor(async () => (await fetch(`${local}/health/ready`)).ok, 'Avenvail')
	const browser = await chromium.launch(launch)
	const context = await browser.newContext()
	const data = reuse ? await recover(context.request) : await seed(browser, context.request)
	for (const theme of ['light', 'dark']) await shoot(browser, data, theme)
	await browser.close()
	console.log(`Screenshots written to ${outDir}`)
}
finally {
	if (!keep) compose('down', '--volumes', '--remove-orphans')
}
