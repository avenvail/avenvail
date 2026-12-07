#!/usr/bin/env node
// Captures every out-of-date verified example again, on a throwaway Avenvail built from this checkout.
// Usage: OPENROUTER_API_KEY=... DISCORD_WEBHOOK_URL=... pnpm capture-examples [slug ...] [--all] [--image <tag>] [--keep]
// An example is out of date when its template or input changed, or it predates dark screenshots or screenshot hashes;
// --all captures every example, slugs pick some. Each runs again with the file name, search, settings, notes and models
// in its result.json. AI examples need OPENROUTER_API_KEY, notification ones DISCORD_WEBHOOK_URL; OCR ones get a local
// worker. --search <slug>=<word> searches for another word, when an AI run worded things differently.
// Needs Docker. --image and --ocr-image skip the builds and use those images; --keep leaves the instance running.
// A template's first example is captured by hand with pnpm capture-example, which this then repeats.
import { spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { createServer } from 'node:net'
import { join, resolve } from 'node:path'
import { parseArgs } from 'node:util'
import { captureArgs, fileHash, screenshotsMatch, templateHash } from '../workflows/library.ts'

const { values: args, positionals } = parseArgs({
	allowPositionals: true,
	options: { 'all': { type: 'boolean' }, 'image': { type: 'string' }, 'ocr-image': { type: 'string' }, 'keep': { type: 'boolean' }, 'search': { type: 'string', multiple: true, default: [] } },
})
const searches = Object.fromEntries(args.search.map(s => [s.slice(0, s.indexOf('=')), s.slice(s.indexOf('=') + 1)]))
const repo = resolve(import.meta.dirname, '../..')
const library = join(repo, 'workflow-library')

function outOfDate(slug, template, result) {
	const example = join(library, slug, 'example')
	if (result.hashes?.template !== templateHash(template)) return 'the template changed'
	if (!existsSync(join(example, result.input.file)) || result.hashes?.input !== fileHash(join(example, result.input.file))) return 'the input changed'
	if (!result.hashes?.screenshots) return 'it has no screenshot hashes'
	if (!screenshotsMatch(example, result.hashes.screenshots)) return 'its screenshots aren\'t the ones its run took'
	if (!existsSync(join(example, 'after-dark.webp'))) return 'it has no dark screenshots'
	return null
}

const services = {
	'OpenRouter': { env: 'OPENROUTER_API_KEY' },
	'Discord webhook': { env: 'DISCORD_WEBHOOK_URL' },
	'Avenvail OCR': {},
}

const plan = []
const skipped = []
let upToDate = 0
for (const slug of readdirSync(library).filter(d => existsSync(join(library, d, 'example', 'result.json'))).sort()) {
	if (positionals.length && !positionals.includes(slug)) continue
	const template = JSON.parse(readFileSync(join(library, slug, 'template.json'), 'utf8'))
	const result = JSON.parse(readFileSync(join(library, slug, 'example', 'result.json'), 'utf8'))
	const reason = args.all || positionals.length ? 'asked for' : outOfDate(slug, template, result)
	if (!reason) {
		upToDate++
		continue
	}
	const capture = captureArgs(template, result)
	const unknown = Object.values(capture.services).filter(s => !services[s])
	if (unknown.length) {
		skipped.push(`${slug}: ${reason}, but it ran on ${unknown.join(', ')}, which this script can't set up. Use pnpm capture-example.`)
		continue
	}
	const missing = Object.values(capture.services).map(s => services[s].env).filter(e => e && !process.env[e])
	if (missing.length) {
		skipped.push(`${slug}: ${reason}; set ${missing.join(' and ')} to capture it.`)
		continue
	}
	plan.push({ slug, result, capture, reason })
}
const report = (captured = 0, failed = 0) => {
	const counts = [captured && `${captured} captured`, failed && `${failed} failed (their examples are unchanged)`, skipped.length && `${skipped.length} skipped`, upToDate && `${upToDate} up to date`]
	if (skipped.length) console.warn(`\nSkipped:\n${skipped.map(s => `- ${s}`).join('\n')}`)
	console.log(`\n${counts.filter(Boolean).join(', ') || 'No examples'}.`)
}
if (!plan.length) {
	report()
	process.exit(skipped.length ? 1 : 0)
}
for (const p of plan) console.log(`${p.slug}: ${p.reason}`)
const needsOcr = plan.some(p => Object.values(p.capture.services).includes('Avenvail OCR'))

function docker(...dockerArgs) {
	const run = spawnSync('docker', dockerArgs, { cwd: repo, encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'] })
	if (run.status !== 0) throw new Error(`docker ${dockerArgs.slice(0, 2).join(' ')} failed.`)
	return run.stdout.trim()
}

function freePort() {
	return new Promise((done) => {
		const server = createServer().listen(0, '127.0.0.1', () => {
			const { port } = server.address()
			server.close(() => done(port))
		})
	})
}

async function waitFor(url, headers = {}) {
	for (let i = 0; i < 120; i++) {
		const res = await fetch(url, { headers }).catch(() => null)
		if (res?.ok) return res
		await new Promise(r => setTimeout(r, 1000))
	}
	throw new Error(`${url} didn't come up within 2 minutes.`)
}

/** The next release from docs/release-notes, as a preview of this commit, so the example says what it ran on. */
function version() {
	const releases = readdirSync(join(repo, 'docs/release-notes')).map(f => f.replace(/\.md$/, '')).filter(v => /^\d+\.\d+\.\d+$/.test(v))
	const latest = releases.sort((a, b) => a.localeCompare(b, 'en', { numeric: true })).at(-1)
	const commit = spawnSync('git', ['rev-parse', '--short', 'HEAD'], { cwd: repo, encoding: 'utf8' }).stdout.trim()
	return `${latest}-preview.${commit}`
}

let image = args.image
if (!image) {
	const v = version()
	image = `avenvail-examples:${v}`
	console.log(`Building ${image}...`)
	spawnSync('docker', ['build', '--build-arg', `VERSION=${v}`, '-t', image, '.'], { cwd: repo, stdio: 'inherit' }).status === 0 || process.exit(1)
}

const id = randomBytes(4).toString('hex')
const network = `avenvail-examples-${id}`
const containers = []
const secret = randomBytes(24).toString('base64url')
const password = randomBytes(18).toString('base64url')
const ocrToken = randomBytes(24).toString('base64url')
let failed = 0
try {
	docker('network', 'create', network)
	let ocrNote
	if (needsOcr) {
		const ocrImage = args['ocr-image'] ?? 'avenvail-ocr-examples'
		if (!args['ocr-image']) {
			console.log('Building the OCR worker...')
			if (spawnSync('docker', ['build', '-f', 'workers/ocr/Dockerfile', '-t', ocrImage, '.'], { cwd: repo, stdio: 'inherit' }).status !== 0) throw new Error('The OCR worker didn\'t build.')
		}
		const ocrPort = await freePort()
		containers.push(docker('run', '-d', '--rm', '--network', network, '--network-alias', 'avenvail-ocr', '-p', `127.0.0.1:${ocrPort}:8080`, '-e', `OCR_TOKEN=${ocrToken}`, ocrImage))
		const manifest = await (await waitFor(`http://127.0.0.1:${ocrPort}/v1/manifest`, { Authorization: `Bearer ${ocrToken}` })).json()
		ocrNote = `${manifest.engine.replace(/^tesseract/, 'Tesseract')}, English`
	}

	const port = await freePort()
	const base = `http://localhost:${port}`
	containers.push(docker('run', '-d', '--rm', '--network', network, '-p', `127.0.0.1:${port}:8080`,
		'-e', `Avenvail__BaseUrl=${base}`, '-e', `Avenvail__BootstrapSecret=${secret}`, '-e', 'Avenvail__SignInsPerMinute=1000', image))
	await waitFor(`${base}/health/ready`)
	console.log(`Avenvail is up at ${base}`)

	let cookie = ''
	const call = async (path, body) => {
		const res = await fetch(base + path, {
			method: 'POST',
			headers: { 'Origin': base, 'X-Avenvail-Request': '1', 'Content-Type': 'application/json', ...(cookie && { Cookie: cookie }) },
			body: JSON.stringify(body),
		})
		const set = res.headers.getSetCookie?.() ?? []
		if (set.length) cookie = set.map(c => c.split(';')[0]).join('; ')
		if (!res.ok) throw new Error(`POST ${path}: ${res.status} ${await res.text()}`)
		return res.status === 204 ? null : res.json()
	}
	await call('/api/v1/setup', { bootstrapSecret: secret, userName: 'maya', password })
	await call('/api/v1/auth/login', { userName: 'maya', password })
	const types = await (await fetch(`${base}/api/v1/connection-types`, { headers: { 'X-Avenvail-Request': '1', 'Cookie': cookie } })).json()
	const preset = (typeId, presetId) => types.items.find(t => t.id === typeId)?.presets?.find(p => p.id === presetId)?.settings ?? {}

	for (const { slug, result, capture } of plan) {
		const connections = []
		for (const [key, service] of Object.entries(capture.services)) {
			const name = `${service} for ${slug}`
			if (service === 'OpenRouter') {
				const typeId = 'avenvail.ai.openai-compatible'
				await call('/api/v1/connections/', { typeId, presetId: 'openrouter', name, settings: {
					...preset(typeId, 'openrouter'),
					apiKey: process.env.OPENROUTER_API_KEY,
					...(capture.models.model && { defaultModel: capture.models.model }),
					...(capture.models.decision && { defaultDecisionModel: capture.models.decision }),
					...(capture.models.extraction && { defaultExtractionModel: capture.models.extraction }),
				} })
			}
			else if (service === 'Discord webhook') {
				await call('/api/v1/connections/', { typeId: 'avenvail.discord.webhook', name, settings: { webhookUrl: process.env.DISCORD_WEBHOOK_URL } })
			}
			else {
				const typeId = 'avenvail.ocr.worker'
				await call('/api/v1/connections/', { typeId, presetId: 'avenvail-ocr', name, allowPrivateNetwork: true, settings: { ...preset(typeId, 'avenvail-ocr'), apiKey: ocrToken } })
			}
			connections.push('--connection', `${key}=${name}`)
		}
		const notes = { ...capture.notes, ...(ocrNote && 'OCR engine' in capture.notes && { 'OCR engine': ocrNote }) }
		console.log(`\n${slug}`)
		const run = spawnSync(process.execPath, [
			join(import.meta.dirname, 'capture-example.mjs'), slug, '--url', base, '--user', 'maya',
			'--file', result.input.file, '--name', result.input.name, '--type', result.input.type, ...connections,
			...Object.entries(capture.set).flatMap(([k, v]) => ['--set', `${k}=${v}`]),
			...Object.entries(notes).flatMap(([k, v]) => ['--note', `${k}=${v}`]),
			...(searches[slug] ?? result.search?.query ? ['--search', searches[slug] ?? result.search.query] : []),
		], { stdio: 'inherit', env: { ...process.env, AVENVAIL_PASSWORD: password } })
		if (run.status !== 0) failed++
	}
	if (args.keep) console.log(`\nLeft running at ${base} (user maya, password ${password}). Stop it with: docker rm -f ${containers.join(' ')} && docker network rm ${network}`)
}
finally {
	if (!args.keep) {
		for (const c of containers) spawnSync('docker', ['rm', '-f', c], { stdio: 'ignore' })
		spawnSync('docker', ['network', 'rm', network], { stdio: 'ignore' })
	}
}
report(plan.length - failed, failed)
if (plan.length > failed) console.log('Check the new screenshots, then commit.')
process.exit(failed || skipped.length ? 1 : 0)
