#!/usr/bin/env node
// Seeds a throwaway Avenvail instance, then saves what its API returns as the public demo's starting data.
// Usage: node demo/scripts/snapshot.mjs   (see demo/README.md for starting the instance)
// DEMO_API defaults to http://127.0.0.1:5080 and DEMO_BOOTSTRAP_SECRET to demo-snapshot-bootstrap-secret; the
// instance's base URL must be https://demo.avenvail.dev.
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium, request as playwrightRequest } from '@playwright/test'
import { samples } from '../../../website/screenshots/samples.mjs'
import { notes } from './notes.mjs'

const demoDir = join(dirname(fileURLToPath(import.meta.url)), '..')
const repo = join(demoDir, '..', '..')
const filesDir = join(demoDir, 'public', 'demo-files')
const cacheDir = join(demoDir, '.cache', 'photos')
const api = process.env.DEMO_API ?? 'http://127.0.0.1:5080'
const secret = process.env.DEMO_BOOTSTRAP_SECRET ?? 'demo-snapshot-bootstrap-secret'
// The instance's base URL, which share and upload links are made from: the demo's own address.
const origin = 'https://demo.avenvail.dev'
const user = { userName: 'maya', password: 'demo snapshot password' }
// Samples left out of folders, so All files shows some files and not only folders.
const loose = new Set(['Garden plan 2027.pdf', 'poster-night-market.png', 'palette-pine-and-clay.png'])
const recording = 'Garden planning call.mp3'
const photos = JSON.parse(readFileSync(join(repo, 'website', 'screenshots', 'photos.json'), 'utf8'))

async function photo(entry) {
	const path = join(cacheDir, entry.file)
	if (!existsSync(path)) {
		mkdirSync(cacheDir, { recursive: true })
		execFileSync('curl', ['-sSfL', '--retry', '5', '--retry-delay', '20', '-A', 'AvenvailDemoSnapshot/1.0 (https://github.com/avenvail/avenvail)', '-o', path, entry.download])
	}
	const buffer = readFileSync(path)
	const hash = createHash('sha256').update(buffer).digest('hex')
	// Wikimedia sometimes re-renders a thumbnail; the license is what matters, so a changed file only warns.
	if (hash !== entry.sha256) console.warn(`${entry.file}: checksum ${hash} differs from photos.json`)
	return buffer
}

// The demo ships every file it shows, so photos are scaled down to keep the download small.
async function smaller(browser, buffer) {
	const page = await browser.newPage()
	const data = await page.evaluate(async (src) => {
		const image = new Image()
		image.src = src
		await image.decode()
		const scale = Math.min(1, 1024 / Math.max(image.width, image.height))
		const canvas = document.createElement('canvas')
		canvas.width = Math.round(image.width * scale)
		canvas.height = Math.round(image.height * scale)
		canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height)
		return canvas.toDataURL('image/jpeg', 0.78)
	}, `data:image/jpeg;base64,${buffer.toString('base64')}`)
	await page.close()
	return Buffer.from(data.split(',')[1], 'base64')
}

async function render(browser, sample) {
	const page = await browser.newPage({ viewport: { width: sample.size?.[0] ?? 900, height: sample.size?.[1] ?? 1200 } })
	await page.setContent(sample.html ?? sample.pdf)
	const buffer = sample.pdf ? await page.pdf({ format: 'A4' }) : await page.screenshot({ type: 'png' })
	const text = await page.evaluate(() => document.body.innerText.replace(/[ \t]+/g, ' ').replace(/\n{2,}/g, '\n').trim())
	await page.close()
	return { buffer, text }
}

function client(request) {
	const headers = { 'Origin': origin, 'X-Avenvail-Request': '1' }
	const call = async (method, path, data, options = {}) => {
		const res = await request.fetch(api + path, { method, headers, data, ...options })
		if (!res.ok()) throw new Error(`${method} ${path}: ${res.status()} ${await res.text()}`)
		return res.status() === 204 ? null : res.json()
	}
	return {
		get: path => call('GET', path),
		post: (path, data) => call('POST', path, data),
		put: (path, data) => call('PUT', path, data),
		patch: (path, data) => call('PATCH', path, data),
		bytes: async (path) => {
			const res = await request.fetch(api + path, { headers })
			return res.ok() ? { body: await res.body(), type: res.headers()['content-type'] } : null
		},
		upload: (folderId, name, mimeType, buffer, origin) => {
			const query = new URLSearchParams()
			if (folderId) query.set('folderId', folderId)
			if (origin) query.set('origin', origin)
			return call('POST', `/api/v1/uploads${query.size ? `?${query}` : ''}`, undefined, { multipart: { file: { name, mimeType, buffer } } })
		},
	}
}

const ref = path => ({ ref: path })

async function settled(a) {
	await new Promise(r => setTimeout(r, 1500))
	const end = Date.now() + 180_000
	while (Date.now() < end) {
		const now = Date.now()
		const jobs = [...(await a.get('/api/v1/jobs?state=queued')).items, ...(await a.get('/api/v1/jobs?state=running')).items]
		const runs = []
		for (const { id } of (await a.get('/api/v1/workflows')).items) runs.push(...(await a.get(`/api/v1/workflows/${id}/runs`)).items)
		if (!jobs.some(job => Date.parse(job.dueAt) <= now) && runs.every(run => run.completedAt)) return
		await new Promise(r => setTimeout(r, 1000))
	}
	throw new Error('Timed out waiting for jobs and workflow runs')
}

async function seed(browser, a) {
	await a.post('/api/v1/setup', { bootstrapSecret: secret, ...user })
	await a.post('/api/v1/auth/login', user)

	const folders = {}
	for (const name of ['Photos', 'Screenshots', 'Receipts', 'Design inspiration', 'Documents', 'Notes', 'Recordings']) {
		folders[name] = (await a.post('/api/v1/folders', { name })).id
	}
	folders.Travel = (await a.post('/api/v1/folders', { name: 'Travel', parentId: folders.Photos })).id
	const fields = {}
	for (const [key, label, type, options] of [['merchant', 'Merchant', 'text'], ['receipt-date', 'Receipt date', 'date'], ['total', 'Total', 'number'], ['status', 'Status', 'choice', ['To do', 'Waiting', 'Done']]]) {
		fields[key] = (await a.post('/api/v1/fields', { key, label, type, options, searchable: true })).id
	}

	// Example connections. The addresses resolve nowhere and the secrets are placeholders: the demo never calls them.
	const connections = {
		ai: await a.post('/api/v1/connections', { typeId: 'avenvail.ai.openai-compatible', presetId: 'ollama', name: 'Ollama on the desktop', settings: { baseUrl: 'http://ollama.home.arpa:11434/v1', defaultModel: 'qwen3-vl:8b' } }),
		ocr: await a.post('/api/v1/connections', { typeId: 'avenvail.ocr.worker', presetId: 'avenvail-ocr', name: 'Avenvail OCR', settings: { url: 'http://avenvail-ocr.home.arpa:8080', apiKey: 'demo-placeholder' } }),
		nas: await a.post('/api/v1/connections', { typeId: 'avenvail.webdav.server', presetId: 'nextcloud', name: 'Home NAS', settings: { url: 'https://nas.home.arpa/remote.php/dav/files/maya/Avenvail/', username: 'maya', password: 'demo-placeholder' } }),
		phone: await a.post('/api/v1/connections', { typeId: 'avenvail.notifications.ntfy', name: 'Phone', settings: { url: 'https://ntfy.home.arpa', topic: 'maya-uploads', markdown: false } }),
		mail: await a.post('/api/v1/connections', { typeId: 'avenvail.email.imap', presetId: 'imap', name: 'Family mail', settings: { address: 'maya@example.com', password: 'demo-placeholder', host: 'mail.home.arpa' } }),
		home: await a.post('/api/v1/connections', { typeId: 'avenvail.homeassistant.server', name: 'Home Assistant', settings: { url: 'http://homeassistant.home.arpa:8123', token: 'demo-placeholder' } }),
		transcribe: await a.post('/api/v1/connections', { typeId: 'avenvail.transcription.worker', presetId: 'avenvail-transcription', name: 'Avenvail Transcription', settings: { url: 'http://avenvail-transcribe.home.arpa:8080', apiKey: 'demo-placeholder', model: 'small' } }),
	}

	const workflows = {}
	async function create(name, definition, layout) {
		const created = await a.post('/api/v1/workflows', { name, definition })
		if (layout) await a.put(`/api/v1/workflows/${created.id}/draft`, { definition, layout })
		await a.post(`/api/v1/workflows/${created.id}/publish`)
		workflows[name] = created.id
		return created.id
	}
	const enable = name => a.post(`/api/v1/workflows/${workflows[name]}/enable`)

	await create('Organize screenshots', {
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
	}, { positions: { 'trigger': { x: 0, y: 42 }, 'is-screenshot': { x: 280, y: 42 }, 'rename': { x: 560, y: 0 }, 'other': { x: 560, y: 84 }, 'move': { x: 840, y: 0 } } })

	await create('Back up photos', {
		schemaVersion: 2,
		kind: 'library',
		trigger: { type: 'avenvail.core.file-uploaded@1', settings: { mimeTypes: ['image/jpeg'], folder: { id: folders.Photos } } },
		steps: [
			{ id: 'load', type: 'avenvail.core.load-content@1', settings: {} },
			{ id: 'compress', type: 'avenvail.images.compress@1', settings: { content: ref('steps.load.content'), quality: 82 } },
			{ id: 'strip', type: 'avenvail.images.strip-metadata@1', settings: { content: ref('steps.compress.content') } },
			{ id: 'copy', type: 'avenvail.webdav.copy@1', settings: { connection: { id: connections.nas.id }, content: ref('steps.strip.content'), folder: { template: 'Photos/{{ trigger.file.createdAt | date: \'yyyy\' }}' } } },
		],
		edges: [
			{ from: 'trigger', to: 'load' },
			{ from: 'load', to: 'compress' },
			{ from: 'compress', to: 'strip' },
			{ from: 'strip', to: 'copy' },
		],
	})

	await create('Tag pasted code', {
		schemaVersion: 2,
		kind: 'library',
		trigger: { type: 'avenvail.core.paste-saved@1', settings: { kind: 'code' } },
		steps: [
			{ id: 'tag', type: 'avenvail.core.add-tags@1', settings: { names: ['snippet'] } },
			{ id: 'move', type: 'avenvail.core.move-to-folder@1', settings: { folder: { id: folders.Notes } } },
		],
		edges: [{ from: 'trigger', to: 'tag' }, { from: 'tag', to: 'move' }],
	})

	for (const [templateId, resources] of [
		['avenvail.ocr.searchable-images', { ocr: { id: connections.ocr.id } }],
		['avenvail.ai.receipts', { ai: { id: connections.ai.id }, merchant: { id: fields.merchant }, date: { id: fields['receipt-date'] }, total: { id: fields.total }, receipts: { id: folders.Receipts } }],
		['avenvail.ai.upload-summaries', { ai: { id: connections.ai.id }, notify: { id: connections.phone.id } }],
		['avenvail.transcription.meeting-notes', { transcription: { id: connections.transcribe.id }, ai: { id: connections.ai.id }, recordings: { id: folders.Recordings } }],
	]) {
		const imported = await a.post('/api/v1/workflows/import', { templateId, resources })
		const { workflow } = await a.get(`/api/v1/workflows/${imported.id}`)
		if (templateId !== 'avenvail.ai.upload-summaries') await a.post(`/api/v1/workflows/${imported.id}/publish`)
		workflows[workflow.name] = imported.id
	}

	const files = {}
	const texts = {}
	const origins = {}
	const tagged = async (file, tags) => {
		for (const name of tags) await a.post(`/api/v1/files/${file.id}/tags`, { name })
	}
	await enable('Tag pasted code')
	// Oldest first: notes, then documents and screenshots, then the photos that open the library.
	for (const note of notes) {
		const file = await a.upload(note.paste ? null : folders.Notes, note.name, note.mimeType, Buffer.from(note.text), note.paste ? 'paste' : undefined)
		files[note.name] = file
		if (note.paste) origins[file.id] = 'paste'
		await settled(a)
		await tagged(file, note.tags ?? [])
		if (note.status) await a.put(`/api/v1/files/${file.id}/fields/${fields.status}`, { value: note.status })
	}
	// Screenshots after the other samples, once Organize screenshots is on, so it only runs for them.
	let organizing = false
	const ordered = [...samples].sort((a, b) => Number(a.name.startsWith('Screenshot')) - Number(b.name.startsWith('Screenshot')))
	for (const sample of ordered) {
		if (sample.name.startsWith('Screenshot') && !organizing) {
			await enable('Organize screenshots')
			organizing = true
		}
		const { buffer, text } = await render(browser, sample)
		const file = await a.upload(sample.folder && !loose.has(sample.name) ? folders[sample.folder] : null, sample.name, sample.pdf ? 'application/pdf' : 'image/png', buffer)
		await settled(a)
		files[sample.name] = file
		texts[file.id] = text
		await tagged(file, sample.tags)
		for (const [key, value] of Object.entries(sample.fields ?? {})) await a.put(`/api/v1/files/${file.id}/fields/${fields[key]}`, { value })
	}
	// The demo gives the meeting recording its transcript when it loads (demo/mock/transcripts.ts), as no engine runs here.
	files[recording] = await a.upload(folders.Recordings, recording, 'audio/mpeg', readFileSync(join(demoDir, 'scripts', 'recordings', 'garden-planning-call.mp3')))
	await settled(a)
	// Photos last, so they lead the library.
	for (const entry of photos) {
		const folder = entry.tags.includes('travel') ? folders.Travel : folders.Photos
		files[entry.name] = await a.upload(folder, entry.name, 'image/jpeg', await smaller(browser, await photo(entry)))
		await tagged(files[entry.name], entry.tags)
	}
	await settled(a)
	for (const name of ['Back up photos', 'Make images searchable', 'Extract receipt details', 'Meeting notes from a recording']) await enable(name)

	const inDays = days => new Date(Date.now() + days * 86_400_000).toISOString()
	for (const [name, options] of [
		['Chateau Frontenac at dusk.jpg', { expiresAt: null }],
		['poster-night-market.png', { expiresAt: null, name: 'Market flyer' }],
		['poster-night-market.png', { expiresAt: inDays(7), name: 'Print shop', password: 'demo placeholder password', maxDownloads: 3 }],
		['Garden plan 2027.pdf', { expiresAt: inDays(14), password: 'demo placeholder password' }],
		['Dog on the pier.jpg', { expiresAt: inDays(30), name: 'Family' }],
	]) await a.post(`/api/v1/files/${files[name].id}/shares`, options)
	await a.post('/api/v1/shares', { folderId: folders['Design inspiration'], name: 'Moodboard for Sam', expiresAt: inDays(21) })

	await a.post('/api/v1/upload-links', { title: 'Photos from the reunion', message: 'Drop anything you took on Saturday. Thank you!', folderId: folders.Photos, expiresAt: inDays(10), fileTypes: ['image', 'video'] })
	await a.post('/api/v1/upload-links', { title: 'Receipts for the shared trip', folderId: folders.Receipts, maxFiles: 20, fileTypes: ['image', 'document'] })

	await a.post('/api/v1/short-links', { url: 'https://docs.avenvail.dev/automations', code: 'automations' })
	await a.post('/api/v1/short-links', { url: 'https://github.com/avenvail/avenvail/releases' })

	return { texts, origins }
}

async function capture(a, texts, origins) {
	const strip = (value) => {
		if (Array.isArray(value)) return value.map(strip)
		if (value && typeof value === 'object') return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, k === 'pluginRelease' && typeof v === 'string' ? v.replace(/\+.*$/, '') : strip(v)]))
		return value
	}
	const listAll = async (path) => {
		const items = []
		let cursor = null
		do {
			const page = await a.get(`${path}${path.includes('?') ? '&' : '?'}limit=100${cursor ? `&cursor=${encodeURIComponent(cursor)}` : ''}`)
			items.push(...page.items)
			cursor = page.nextCursor ?? null
		} while (cursor)
		return items
	}

	rmSync(filesDir, { recursive: true, force: true })
	mkdirSync(filesDir, { recursive: true })
	const fileList = await listAll('/api/v1/files?recursive=true')
	const files = []
	for (const item of fileList) {
		const detail = await a.get(`/api/v1/files/${item.id}`)
		const content = await a.bytes(`/api/v1/files/${item.id}/content`)
		writeFileSync(join(filesDir, item.id), content.body)
		let thumbnailType = null
		if (item.thumbnailUrl) {
			const thumbnail = await a.bytes(`/api/v1/files/${item.id}/thumbnail`)
			if (thumbnail) {
				writeFileSync(join(filesDir, `${item.id}.thumbnail`), thumbnail.body)
				thumbnailType = thumbnail.type
			}
		}
		files.push({ detail, text: texts[item.id] ?? (item.mimeType.startsWith('text/') ? content.body.toString('utf8') : null), thumbnailType, origin: origins[item.id] ?? null })
	}

	const workflows = []
	for (const item of (await a.get('/api/v1/workflows')).items) {
		const detail = await a.get(`/api/v1/workflows/${item.id}`)
		const runs = []
		for (const run of (await a.get(`/api/v1/workflows/${item.id}/runs?limit=100`)).items) runs.push(await a.get(`/api/v1/workflow-runs/${run.id}`))
		workflows.push({ detail, runs })
	}
	const connections = []
	for (const item of (await a.get('/api/v1/connections')).items) {
		connections.push({ detail: await a.get(`/api/v1/connections/${item.id}`), usage: await a.get(`/api/v1/connections/${item.id}/usage`).catch(() => null) })
	}

	return strip({
		capturedAt: new Date().toISOString(),
		instance: await a.get('/api/v1/instance'),
		me: await a.get('/api/v1/auth/me'),
		folders: (await a.get('/api/v1/folders')).items,
		tags: (await a.get('/api/v1/tags')).items,
		fields: await a.get('/api/v1/fields'),
		files,
		// Counters a few weeks of real visitors would have left.
		shares: (await listAll('/api/v1/shares')).map((share, i) => ({ ...share, views: [41, 12, 3, 7, 18, 26][i % 6], downloads: [9, 2, 1, 2, 5, 4][i % 6] })),
		uploadLinks: await listAll('/api/v1/upload-links'),
		shortLinks: await listAll('/api/v1/short-links'),
		workflows,
		connections,
		catalog: {
			nodes: (await a.get('/api/v1/workflow-nodes')).items,
			connectionTypes: await a.get('/api/v1/connection-types'),
		},
	})
}

const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
const request = await playwrightRequest.newContext()
try {
	const a = client(request)
	const { texts, origins } = await seed(browser, a)
	const snapshot = await capture(a, texts, origins)
	writeFileSync(join(demoDir, 'public', 'demo-seed.json'), `${JSON.stringify(snapshot, null, '\t')}\n`)
	console.log(`Saved ${snapshot.files.length} files, ${snapshot.workflows.length} workflows and ${snapshot.catalog.nodes.length} step types`)
}
finally {
	await request.dispose()
	await browser.close()
}
