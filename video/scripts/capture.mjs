// Captures the product shots the film uses from the static public demo (frontend/, `pnpm demo:generate`, then
// `node demo/scripts/serve.mjs`) and, for the public share and upload pages, from a real instance. Writes PNGs and
// public/captures/manifest.json with the boxes of the elements the camera and cursor move to, in CSS pixels.
//
//   DEMO_URL      the served demo (default http://127.0.0.1:4180)
//   INSTANCE_URL  a fresh Avenvail instance for the public pages (default http://127.0.0.1:5090), see README
//   CHROMIUM_PATH a Chromium binary, when Playwright's own isn't installed
//   ONLY          comma-separated shot groups to retake: library, workflow, sharing, public
import { mkdirSync, readFileSync, writeFileSync, existsSync } from 'node:fs'
import { createRequire } from 'node:module'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const require = createRequire(import.meta.url)
const { chromium } = require('playwright')

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const out = join(root, 'public/captures')
mkdirSync(out, { recursive: true })
const manifestPath = join(out, 'manifest.json')
const manifest = existsSync(manifestPath) ? JSON.parse(readFileSync(manifestPath, 'utf8')) : {}

const DEMO = process.env.DEMO_URL ?? 'http://127.0.0.1:4180'
const INSTANCE = process.env.INSTANCE_URL ?? 'http://127.0.0.1:5090'
const HOST = 'https://files.example.com'
const SCALE = Number(process.env.SCALE ?? 2)
const only = process.env.ONLY ? new Set(process.env.ONLY.split(',')) : null
const VIEW = { width: 1920, height: 1080 }

const hide = `
	[data-testid="demo-notice"], [data-testid="simulated-badge"] { display: none !important; }
	*, *::before, *::after { caret-color: transparent !important; }
	::-webkit-scrollbar { display: none; }
`

// The demo is served under a believable address so links in the UI read like a real install.
async function proxy(context, target) {
	await context.route(`${HOST}/**`, async (route) => {
		const request = route.request()
		const url = new URL(request.url())
		const headers = { ...request.headers(), host: new URL(target).host, 'x-forwarded-proto': 'https', 'x-forwarded-host': 'files.example.com' }
		const response = await fetch(target + url.pathname + url.search, { method: request.method(), headers, body: request.postDataBuffer() ?? undefined, redirect: 'manual' })
		const body = Buffer.from(await response.arrayBuffer())
		const responseHeaders = Object.fromEntries(response.headers.entries())
		delete responseHeaders['content-encoding']
		delete responseHeaders['content-length']
		if (responseHeaders.location) responseHeaders.location = responseHeaders.location.replace(target, HOST)
		delete responseHeaders['set-cookie']
		const cookies = response.headers.getSetCookie().map((raw) => {
			const [pair, ...attributes] = raw.split(';').map(part => part.trim())
			const [name, ...value] = pair.split('=')
			const path = attributes.find(a => a.toLowerCase().startsWith('path='))?.slice(5) ?? '/'
			return { name, value: value.join('='), url: undefined, domain: 'files.example.com', path, secure: true, httpOnly: attributes.some(a => a.toLowerCase() === 'httponly'), sameSite: 'Lax' }
		})
		if (cookies.length) await context.addCookies(cookies)
		await route.fulfill({ status: response.status, headers: responseHeaders, body })
	})
}

const browser = await chromium.launch({ executablePath: process.env.CHROMIUM_PATH || undefined })

async function open(target, viewport = VIEW, colorScheme = 'dark') {
	const context = await browser.newContext({ viewport, deviceScaleFactor: SCALE, colorScheme, locale: 'en-US', timezoneId: 'America/Toronto', permissions: ['clipboard-read', 'clipboard-write'] })
	await proxy(context, target)
	const page = await context.newPage()
	page.on('pageerror', e => console.warn('page error:', e.message))
	page.on('response', r => { if (r.status() >= 400) console.warn('http', r.status(), r.url()) })
	page.on('console', m => { if (m.type() === 'error') console.warn('console:', m.text().slice(0, 300)) })
	return { context, page }
}

async function settle(page, ms = 600) {
	await page.addStyleTag({ content: hide }).catch(() => {})
	await page.evaluate(() => {
		for (const el of document.querySelectorAll('p, div')) {
			if (el.childElementCount === 0 && el.textContent.trim().startsWith('Simulated in the demo')) el.style.display = 'none'
		}
	}).catch(() => {})
	await page.mouse.move(page.viewportSize().width - 2, page.viewportSize().height - 2)
	await page.waitForLoadState('networkidle').catch(() => {})
	await page.evaluate(() => document.fonts.ready)
	await page.waitForTimeout(ms)
}

async function box(locator) {
	const b = await locator.first().boundingBox()
	if (!b) throw new Error(`No box for ${locator}`)
	return { x: Math.round(b.x), y: Math.round(b.y), w: Math.round(b.width), h: Math.round(b.height) }
}

async function shot(page, name, boxes = {}, options = {}) {
	await settle(page, options.wait)
	const resolved = {}
	for (const [key, locator] of Object.entries(boxes)) resolved[key] = typeof locator.boundingBox === 'function' ? await box(locator) : locator
	await page.screenshot({ path: join(out, `${name}.png`), ...options.screenshot })
	const size = options.screenshot?.clip ?? page.viewportSize()
	manifest[name] = { width: size.width, height: size.height, boxes: resolved }
	writeFileSync(manifestPath, `${JSON.stringify(manifest, null, '\t')}\n`)
	console.log('captured', name)
}

// In-app navigation keeps caches the editor reads, such as folder names in step summaries.
async function spaGo(page, path) {
	if (!page.url().startsWith(HOST)) {
		await page.goto(`${HOST}/`)
		await page.getByTestId('folder-tree').waitFor()
	}
	await page.evaluate((path) => {
		history.pushState({}, '', path)
		dispatchEvent(new PopStateEvent('popstate', { state: history.state }))
	}, path)
}

async function api(page, method, path, body) {
	return page.evaluate(async ({ method, path, body }) => {
		const response = await fetch(path, { method, headers: { 'X-Avenvail-Request': '1', ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined })
		const text = await response.text()
		if (!response.ok) throw new Error(`${method} ${path}: ${response.status} ${text}`)
		return text ? JSON.parse(text) : null
	}, { method, path, body })
}

// Invented receipt for the workflow run, photographed on a table. Its text is what OCR would read from it.
const receipt = {
	name: 'IMG_2041.jpg',
	store: 'LAKESIDE COFFEE ROASTERS',
	address: '88 Harbour St · Port Ellis',
	lines: [[2, 'Flat white', 9.0], [1, 'Almond croissant', 4.75], [1, 'Beans, Ethiopia 250g', 16.5]],
	date: '12/04/2026',
	time: '09:12',
	card: 'VISA ****',
}
receipt.tax = Math.round(receipt.lines.reduce((s, [, , p]) => s + p, 0) * 0.0825 * 100) / 100
receipt.total = receipt.lines.reduce((s, [, , p]) => s + p, 0) + receipt.tax
receipt.text = [receipt.store, receipt.address, ...receipt.lines.flatMap(([q, item, price]) => [`${q} ${item}`, price.toFixed(2)]), 'Tax 8.25%', receipt.tax.toFixed(2), 'TOTAL', `$${receipt.total.toFixed(2)}`, receipt.card, `$${receipt.total.toFixed(2)}`, receipt.date, receipt.time, 'Customer receipt · Thank you'].join('\n')

async function renderReceipt() {
	const context = await browser.newContext({ viewport: { width: 900, height: 1200 }, deviceScaleFactor: 1 })
	const page = await context.newPage()
	const mono = `font-family: 'JetBrains Mono', 'Cascadia Code', Menlo, monospace;`
	const row = (l, r, bold = false) => `<div style="display:flex;justify-content:space-between;${bold ? 'font-weight:700;' : ''}"><span>${l}</span><span>${r}</span></div>`
	await page.setContent(`<body style="margin:0;background:radial-gradient(circle at 30% 20%,#b9a58a,#8a7458);display:grid;place-items:center;height:100vh">
		<div style="${mono}width:520px;background:#fbfaf6;padding:48px 40px;font-size:19px;line-height:1.55;color:#262626;transform:rotate(-2deg);box-shadow:0 8px 30px rgba(0,0,0,.35)">
			<div style="text-align:center;font-size:26px;font-weight:700;letter-spacing:.06em">${receipt.store}</div>
			<div style="text-align:center;margin-bottom:24px">${receipt.address}</div>
			${receipt.lines.map(([q, item, price]) => row(`${q} ${item}`, price.toFixed(2))).join('')}
			<div style="border-top:2px dashed #888;margin:16px 0"></div>
			${row('Tax 8.25%', receipt.tax.toFixed(2))}
			${row('TOTAL', `$${receipt.total.toFixed(2)}`, true)}
			<div style="border-top:2px dashed #888;margin:16px 0"></div>
			${row(receipt.card, `$${receipt.total.toFixed(2)}`)}
			${row(receipt.date, receipt.time)}
			<div style="text-align:center;margin-top:28px">Customer receipt · Thank you</div>
		</div></body>`)
	const buffer = await page.screenshot({ type: 'jpeg', quality: 88 })
	writeFileSync(join(out, 'receipt-photo.jpg'), buffer)
	await context.close()
	return buffer
}

// The receipt workflow from workflow-library/extract-receipt-details, extended with OCR, a tag and a notification.
function receiptWorkflow({ ocr, ai, phone, receiptsFolder, fields }) {
	return {
		schemaVersion: 1,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { mimeTypes: ['image/png', 'image/jpeg', 'image/webp'] } },
		steps: [
			{ id: 'load', type: 'avenvail.core.load-content@1', settings: {} },
			{ id: 'ocr', type: 'avenvail.ocr.extract-text@1', settings: { connection: { id: ocr }, image: { ref: 'steps.load.content' }, preset: 'document' } },
			{ id: 'detect', type: 'avenvail.ai.detect@1', settings: { connection: { id: ai }, method: 'language', question: 'Is this a receipt, invoice or order confirmation?', text: { ref: 'steps.ocr.text' } } },
			{ id: 'extract', type: 'avenvail.ai.extract@1', settings: { connection: { id: ai }, method: 'language', text: { ref: 'steps.ocr.text' }, fields: [
				{ key: 'merchant', label: 'Merchant', type: 'text', description: 'The store or business name.' },
				{ key: 'date', label: 'Date', type: 'date', description: 'The date of the purchase.' },
				{ key: 'total', label: 'Total', type: 'number', description: 'The total paid, without the currency symbol.' },
			] } },
			{ id: 'set-merchant', type: 'avenvail.core.set-field@1', settings: { field: { id: fields.merchant }, value: { ref: 'steps.extract.merchant' } } },
			{ id: 'set-date', type: 'avenvail.core.set-field@1', settings: { field: { id: fields.date }, value: { ref: 'steps.extract.date' } } },
			{ id: 'set-total', type: 'avenvail.core.set-field@1', settings: { field: { id: fields.total }, value: { ref: 'steps.extract.total' } } },
			{ id: 'tag', type: 'avenvail.core.add-tags@1', settings: { names: ['receipts'] } },
			{ id: 'move', type: 'avenvail.core.move-to-folder@1', settings: { folder: { id: receiptsFolder } } },
			{ id: 'notify', type: 'avenvail.core.notify@1', settings: { connection: { id: phone }, title: 'Receipt filed', text: '{{ steps.extract.merchant }}, ${{ steps.extract.total }}' } },
		],
		edges: [
			{ from: 'trigger', to: 'load' },
			{ from: 'load', to: 'ocr' },
			{ from: 'ocr', to: 'detect' },
			{ from: 'detect', port: 'yes', to: 'extract' },
			{ from: 'extract', to: 'set-merchant' },
			{ from: 'set-merchant', to: 'set-date' },
			{ from: 'set-date', to: 'set-total' },
			{ from: 'set-total', to: 'tag' },
			{ from: 'tag', to: 'move' },
			{ from: 'move', to: 'notify' },
		],
	}
}

const ids = {}
const items = r => r.items ?? r

async function prepare(page) {
	await page.goto(`${HOST}/`)
	await page.getByTestId('folder-tree').waitFor()
	const workflows = items(await api(page, 'GET', '/api/v1/workflows'))
	const connections = items(await api(page, 'GET', '/api/v1/connections'))
	const folders = items(await api(page, 'GET', '/api/v1/folders'))
	const fields = items(await api(page, 'GET', '/api/v1/fields'))
	const byName = (list, name) => list.find(x => x.name === name || x.label === name)
	ids.receiptsWorkflow = byName(workflows, 'Extract receipt details').id
	ids.searchable = byName(workflows, 'Make images searchable').id
	ids.receiptsFolder = byName(folders, 'Receipts').id
	ids.photosFolder = byName(folders, 'Photos').id
	const definition = receiptWorkflow({
		ocr: byName(connections, 'Avenvail OCR').id,
		ai: byName(connections, 'Ollama on the desktop').id,
		phone: byName(connections, 'Phone').id,
		receiptsFolder: ids.receiptsFolder,
		fields: { merchant: byName(fields, 'Merchant').id, date: byName(fields, 'Receipt date').id, total: byName(fields, 'Total').id },
	})
	await api(page, 'PUT', `/api/v1/workflows/${ids.receiptsWorkflow}/draft`, { definition })
	await api(page, 'POST', `/api/v1/workflows/${ids.receiptsWorkflow}/publish`)
	// The demo clears the draft on publish, which its editor can't open; a real server keeps it.
	await api(page, 'PUT', `/api/v1/workflows/${ids.receiptsWorkflow}/draft`, { definition })
	await api(page, 'POST', `/api/v1/workflows/${ids.searchable}/disable`, { cancelRuns: false })
	await api(page, 'POST', `/api/v1/workflows/${ids.receiptsWorkflow}/disable`, { cancelRuns: false })
}

// Builds Files from seeded photos (cropped, so they're new files) and drops them on the page like a desktop drag.
async function dropFiles(page, files, { release = true } = {}) {
	await page.evaluate(async ({ files, release }) => {
		const items = []
		for (const f of files) {
			const blob = await (await fetch(f.src)).blob()
			let out = blob
			if (f.crop) {
				const bitmap = await createImageBitmap(blob)
				const [x, y, w, h] = f.crop.map((v, i) => Math.round(v * (i % 2 ? bitmap.height : bitmap.width)))
				const canvas = new OffscreenCanvas(w, h)
				canvas.getContext('2d').drawImage(bitmap, x, y, w, h, 0, 0, w, h)
				out = await canvas.convertToBlob({ type: 'image/jpeg', quality: 0.9 })
			}
			items.push(new File([out], f.name, { type: f.type ?? out.type }))
		}
		const transfer = new DataTransfer()
		for (const item of items) transfer.items.add(item)
		const target = document.elementFromPoint(window.innerWidth * 0.6, window.innerHeight * 0.6)
		target.dispatchEvent(new DragEvent('dragenter', { bubbles: true, cancelable: true, dataTransfer: transfer }))
		target.dispatchEvent(new DragEvent('dragover', { bubbles: true, cancelable: true, dataTransfer: transfer }))
		window.__drop = () => target.dispatchEvent(new DragEvent('drop', { bubbles: true, cancelable: true, dataTransfer: transfer }))
		if (release) window.__drop()
	}, { files, release })
}

async function seededAsset(page, name) {
	const files = (await api(page, 'GET', '/api/v1/files?pageSize=200')).items
	const file = files.find(f => f.name === name)
	return { id: file.id, src: `/api/v1/files/${file.id}/content` }
}

async function library(page) {
	await page.goto(`${HOST}/`)
	await page.getByTestId('file-card').first().waitFor()
	await shot(page, 'library', {
		upload: page.getByRole('button', { name: 'Upload' }),
		search: page.getByTestId('file-search'),
		photos: page.getByTestId('folder-tree').getByText('Photos', { exact: true }),
		grid: page.getByTestId('file-card').first(),
	})

	const photos = [
		{ ...(await seededAsset(page, 'Komos bay, Crete.jpg')), name: 'IMG_4127.jpg', crop: [0.1, 0.05, 0.75, 0.9] },
		{ ...(await seededAsset(page, 'Petit Champlain at night.jpg')), name: 'IMG_4131.jpg', crop: [0.15, 0.1, 0.7, 0.85] },
		{ ...(await seededAsset(page, 'Dordogne valley.jpg')), name: 'DSC00412.jpg', crop: [0.0, 0.1, 0.8, 0.9] },
	]
	await dropFiles(page, photos, { release: false })
	await page.waitForTimeout(300)
	await shot(page, 'library-drop', {}, { wait: 200 })
	await page.evaluate(() => window.__drop())
	await page.getByTestId('file-card').filter({ hasText: 'DSC00412.jpg' }).waitFor()
	await page.waitForTimeout(2500)
	await shot(page, 'library-uploaded', {
		first: page.getByTestId('file-card').nth(0),
		second: page.getByTestId('file-card').nth(1),
		third: page.getByTestId('file-card').nth(2),
	}, { wait: 1500 })
	await page.getByText('uploads complete').locator('..').getByRole('button').last().click()

	await page.getByTestId('folder-tree').getByText('Photos', { exact: true }).click()
	await page.getByTestId('folder-heading').filter({ hasText: 'Photos' }).waitFor()
	const subject = page.getByTestId('file-card').filter({ hasText: 'Gulf fritillary' })
	await subject.waitFor()
	await shot(page, 'library-photos', { subject })

	await subject.click()
	await page.getByTestId('file-detail').waitFor()
	await shot(page, 'library-inspector', {
		subject,
		detail: page.getByTestId('file-detail'),
		tags: page.getByTestId('file-tags'),
		fields: page.getByTestId('file-fields'),
	}, { wait: 1200 })

	const tags = page.getByTestId('file-tags')
	await tags.click()
	await page.keyboard.type('butterflies', { delay: 40 })
	await shot(page, 'library-tagging', { tags }, { wait: 400 })
	await page.getByRole('option', { name: /Create/ }).click()
	await page.waitForTimeout(500)
	await page.getByTestId('file-detail').getByText('Tags', { exact: true }).click()
	await shot(page, 'library-tagged', { tags, detail: page.getByTestId('file-detail') }, { wait: 800 })

	await page.getByTestId('folder-tree-root').click()
	await page.waitForTimeout(800)
	const search = page.getByTestId('file-search')
	await search.click()
	await page.keyboard.type('sourdough', { delay: 60 })
	await page.getByTestId('result-count').waitFor()
	await shot(page, 'library-search', { search, results: page.getByTestId('file-list').or(page.getByTestId('file-card').first()) }, { wait: 1200 })

	const bakery = page.getByTestId('file-card').filter({ hasText: 'receipt-hearth-bakery' })
	await bakery.click()
	await page.getByTestId('file-fields').waitFor()
	await shot(page, 'library-receipt', { bakery, fields: page.getByTestId('file-fields'), detail: page.getByTestId('file-detail') }, { wait: 1200 })
	await bakery.dblclick()
	await page.getByTestId('preview-name').waitFor()
	await shot(page, 'library-preview', {}, { wait: 1200 })
	await page.keyboard.press('Escape')
}

async function uploadReceipt(page) {
	const photo = await renderReceipt()
	const id = await page.evaluate(async ({ bytes, name }) => {
		const form = new FormData()
		form.append('file', new File([new Uint8Array(bytes)], name, { type: 'image/jpeg' }))
		const response = await fetch('/api/v1/uploads', { method: 'POST', headers: { 'X-Avenvail-Request': '1' }, body: form })
		const body = await response.json()
		return body.id ?? body.file?.id ?? JSON.stringify(body)
	}, { bytes: [...photo], name: receipt.name })
	// The demo's OCR is simulated from a file's known text; give it what a real OCR engine reads from this photo. The
	// tab saves its state on unload, so the text goes in before the app starts on the next load.
	console.log('uploaded', id)
	await page.waitForTimeout(1500)
	await page.addInitScript(({ id, text }) => {
		const key = 'avenvail-demo:state'
		const state = JSON.parse(sessionStorage.getItem(key) ?? 'null')
		const file = state?.files.find(f => f.detail.id === id)
		if (file && file.text !== text) {
			file.text = text
			sessionStorage.setItem(key, JSON.stringify(state))
		}
	}, { id, text: receipt.text })
	await page.reload()
	await page.getByTestId('folder-tree').waitFor()
	return id
}

async function workflow(page, context) {
	ids.receipt = await uploadReceipt(page)
	await api(page, 'POST', `/api/v1/workflows/${ids.receiptsWorkflow}/enable`)
	const started = await api(page, 'POST', `/api/v1/workflows/${ids.receiptsWorkflow}/runs`, { fileIds: [ids.receipt] })
	console.log('run started', JSON.stringify(started).slice(0, 200))
	let runId
	for (let i = 0; i < 60; i++) {
		const runs = items(await api(page, 'GET', `/api/v1/workflows/${ids.receiptsWorkflow}/runs`))
		const latest = runs[0]
		if (latest && ['succeeded', 'failed', 'cancelled'].includes(latest.state)) {
			runId = latest.id
			console.log('run', latest.state)
			const detail = await api(page, 'GET', `/api/v1/workflow-runs/${latest.id}`)
			console.log(JSON.stringify(detail.steps?.find(st => st.state === 'failed') ?? 'ok').slice(0, 1500))
			break
		}
		await page.waitForTimeout(500)
	}
	ids.run = runId
	// The demo engine doesn't record which workflow set a field, so the inspector would say "a deleted workflow"; a real
	// server names it.
	await page.addInitScript(({ id, name }) => {
		const key = 'avenvail-demo:state'
		const state = JSON.parse(sessionStorage.getItem(key) ?? 'null')
		let changed = false
		for (const file of state?.files ?? []) {
			for (const field of file.detail.fields ?? []) {
				const p = field.provenance ?? field.value?.provenance
				if (p?.source === 'workflow' && !p.workflowName) {
					p.workflowId = id
					p.workflowName = name
					changed = true
				}
			}
		}
		if (changed) sessionStorage.setItem(key, JSON.stringify(state))
	}, { id: ids.receiptsWorkflow, name: 'Extract receipt details' })

	await page.goto(`${HOST}/`)
	await page.getByTestId('folder-tree').waitFor()
	await spaGo(page, `/automations/${ids.receiptsWorkflow}`)
	await page.locator('.vue-flow__node').first().waitFor()
	await shot(page, 'workflow-editor', { canvas: page.locator('.vue-flow') }, { wait: 1500 })

	// sessionStorage is per tab, so the wide shots reuse this tab.
	const wide = page
	await wide.evaluate(() => Object.keys(localStorage).filter(k => k.startsWith('avenvail:workflow-viewport:')).forEach(k => localStorage.removeItem(k)))
	await wide.setViewportSize({ width: 4600, height: 900 })
	for (const [name, url] of [['workflow-canvas', `/automations/${ids.receiptsWorkflow}`], ['workflow-canvas-run', `/automations/runs/${runId}`]]) {
		await spaGo(wide, '/automations')
		await wide.waitForTimeout(500)
		await spaGo(wide, url)
		await wide.locator('.vue-flow__node').first().waitFor()
		await settle(wide, 1500)
		const canvas = wide.locator('.vue-flow')
		const c = await box(canvas)
		const nodes = {}
		for (const node of await wide.locator('.vue-flow__node').all()) {
			const id = await node.getAttribute('data-id')
			const b = await box(node)
			nodes[id] = { x: b.x - c.x, y: b.y - c.y, w: b.w, h: b.h }
		}
		await wide.screenshot({ path: join(out, `${name}.png`), clip: { x: c.x, y: c.y, width: c.w, height: c.h } })
		manifest[name] = { width: c.w, height: c.h, boxes: nodes }
		writeFileSync(manifestPath, `${JSON.stringify(manifest, null, '\t')}\n`)
		console.log('captured', name)
	}
	await wide.setViewportSize(VIEW)

	await spaGo(page, `/automations/runs/${runId}`)
	await page.locator('.vue-flow__node').first().waitFor()
	await shot(page, 'workflow-run', {}, { wait: 1500 })

	await page.goto(`${HOST}/?folder=${ids.receiptsFolder}&file=${ids.receipt}`)
	await page.getByTestId('file-fields').waitFor()
	await shot(page, 'workflow-organized', {
		receipt: page.getByTestId('file-card').filter({ hasText: receipt.name }),
		detail: page.getByTestId('file-detail'),
		fields: page.getByTestId('file-fields'),
		tags: page.getByTestId('file-tags'),
	}, { wait: 2000 })
}

async function catalog(page) {
	await page.goto(`${HOST}/automations/templates`)
	await page.getByText('Extract receipt details').first().waitFor()
	await shot(page, 'templates', { receipt: page.getByText('Extract receipt details').first() }, { wait: 1200 })

	await page.goto(`${HOST}/automations/connections`)
	await page.getByTestId('connection-new').click()
	await page.getByRole('dialog').waitFor()
	await shot(page, 'connections-picker', { dialog: page.getByRole('dialog') }, { wait: 1200 })
	await page.keyboard.press('Escape')
}

async function sharing(page) {
	await page.goto(`${HOST}/?folder=${ids.photosFolder}`)
	const cove = page.getByTestId('file-card').filter({ hasText: 'Cove at Cap Hmem' })
	await cove.click()
	await page.getByTestId('file-detail').waitFor()
	const create = page.getByTestId('file-detail').getByRole('button', { name: 'Create share link' })
	await shot(page, 'share-inspector', { cove, create }, { wait: 1000 })
	await create.click()
	await page.getByRole('dialog').waitFor()
	const dialog = page.getByRole('dialog')
	await dialog.getByPlaceholder('For example, Client review').fill('For Sam')
	await dialog.getByText('Link protection').click()
	await dialog.getByText('Require a password').click()
	await dialog.locator('input[type=password]').fill('harbour-light-42')
	await dialog.getByText('Limit downloads').click()
	for (let i = 0; i < 4; i++) await dialog.getByRole('button', { name: /increment/i }).click()
	await page.waitForTimeout(500)
	await shot(page, 'share-dialog', { dialog, create: dialog.getByRole('button', { name: 'Create link' }) }, { wait: 800 })
	await dialog.getByRole('button', { name: 'Create link' }).click()
	await page.waitForTimeout(1200)
	await shot(page, 'share-created', { dialog: page.getByRole('dialog') }, { wait: 800 })
	await page.keyboard.press('Escape')

	await page.goto(`${HOST}/upload-requests`)
	await page.getByRole('button', { name: /request/i }).first().click()
	const request = page.getByRole('dialog')
	await request.waitFor()
	await request.getByRole('textbox').first().fill('Receipts from the team trip')
	await shot(page, 'upload-request-dialog', { dialog: request }, { wait: 800 })
	await request.getByRole('button', { name: /create/i }).last().click()
	await page.waitForTimeout(1200)
	await shot(page, 'upload-request-created', { dialog: page.getByRole('dialog') }, { wait: 800 })
	await page.keyboard.press('Escape')
	await shot(page, 'upload-requests', {}, { wait: 800 })
}

// Public pages come from a real server: the demo can't serve them.
async function publicPages() {
	const { context, page } = await open(INSTANCE)
	const owner = { userName: 'maya', password: 'video capture password' }
	await page.goto(`${HOST}/login`)
	const setup = await page.evaluate(async ({ owner }) => {
		const r = await fetch('/api/v1/setup', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Avenvail-Request': '1' }, body: JSON.stringify({ bootstrapSecret: 'video-capture-bootstrap-secret', ...owner }) })
		return r.status
	}, { owner })
	if (setup >= 400 && setup !== 409) console.warn('setup', setup)
	await page.evaluate(async ({ owner }) => {
		await fetch('/api/v1/auth/login', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Avenvail-Request': '1' }, body: JSON.stringify(owner) })
	}, { owner })

	const seed = await (await fetch(`${DEMO}/demo-seed.json`)).json()
	const cove = seed.files.find(f => f.detail.name === 'Cove at Cap Hmem.jpg').detail
	const bytes = Buffer.from(await (await fetch(`${DEMO}/demo-files/${cove.id}`)).arrayBuffer())
	const file = await page.evaluate(async ({ bytes, name }) => {
		const form = new FormData()
		form.append('file', new File([new Uint8Array(bytes)], name, { type: 'image/jpeg' }))
		return (await fetch('/api/v1/uploads', { method: 'POST', headers: { 'X-Avenvail-Request': '1' }, body: form })).json()
	}, { bytes: [...bytes], name: cove.name })
	await page.waitForTimeout(2000)
	const share = await api(page, 'POST', `/api/v1/files/${file.id}/shares`, { name: 'For Sam', password: 'harbour-light-42', maxDownloads: 5 })
	const link = await api(page, 'POST', '/api/v1/upload-links', { title: 'Receipts from the team trip', message: null, folderId: null, expiresAt: new Date(Date.now() + 7 * 86400000).toISOString(), maxFiles: null, maxFileBytes: null, fileTypes: null })
	await context.close()

	const visitor = await open(INSTANCE, { width: 1280, height: 800 }, 'light')
	const sharePath = new URL(share.url).pathname
	await visitor.page.goto(HOST + sharePath)
	await shot(visitor.page, 'public-share-locked', { url: { text: share.url } }, { wait: 1000 })
	await visitor.page.locator('input[type=password]').fill('harbour-light-42')
	await visitor.page.keyboard.press('Enter')
	await visitor.page.waitForTimeout(1000)
	// A fulfilled redirect isn't followed, so open the page again with the unlock cookie.
	await visitor.page.goto(HOST + sharePath)
	await shot(visitor.page, 'public-share', { url: { text: share.url } }, { wait: 1500 })

	const uploadPath = new URL(link.url).pathname
	await visitor.page.goto(HOST + uploadPath)
	await shot(visitor.page, 'public-upload', { url: { text: link.url } }, { wait: 1000 })
	const input = visitor.page.locator('input[type=file]')
	if (await input.count()) {
		await input.first().setInputFiles({ name: receipt.name, mimeType: 'image/jpeg', buffer: await renderReceipt() })
		await shot(visitor.page, 'public-upload-chosen', { url: { text: link.url } }, { wait: 500 })
		await visitor.page.getByRole('button', { name: 'Upload' }).click()
		await visitor.page.waitForTimeout(3000)
		await shot(visitor.page, 'public-upload-sent', { url: { text: link.url } }, { wait: 1000 })
	}
	await visitor.context.close()
}

const run = await open(DEMO)
await prepare(run.page)
if (!only || only.has('library')) await library(run.page)
if (!only || only.has('workflow')) await workflow(run.page, run.context)
if (!only || only.has('catalog')) await catalog(run.page)
if (!only || only.has('sharing')) await sharing(run.page)
if (!only || only.has('public')) await publicPages()
await browser.close()
