#!/usr/bin/env node
// Captures every out-of-date verified example again, on a throwaway Avenvail built from this checkout.
// Usage: OPENROUTER_API_KEY=... DISCORD_WEBHOOK_URL=... pnpm capture-examples [slug ...] [--all] [--image <tag>] [--keep]
// An example is out of date when its template or input changed, or it predates dark screenshots or screenshot hashes;
// --all captures every example, slugs pick some. Each runs again with the file name, search, settings, notes and models
// in its result.json. AI examples need OPENROUTER_API_KEY, Discord ones DISCORD_WEBHOOK_URL; OCR, ntfy, S3 (SeaweedFS),
// Paperless-ngx and Immich ones get a local server, and ones noting a "Media worker" get Avenvail Media. --search <slug>=<word> searches for another word, when an AI run worded things differently.
// Needs Docker. --image, --ocr-image and --media-image skip the builds and use those images; --keep leaves the instance running.
// A template's first example is captured by hand with pnpm capture-example, which this then repeats, or from
// example/capture.json ({ connections: { <resource key>: <service> }, notes?: { <label>: <value> }, input: { file, name, type, paste?, tag?, ... } }).
import { spawnSync } from 'node:child_process'
import { randomBytes } from 'node:crypto'
import { existsSync, readdirSync, readFileSync } from 'node:fs'
import { createServer } from 'node:net'
import { join, resolve } from 'node:path'
import { parseArgs } from 'node:util'
import { captureArgs, fileHash, screenshotsMatch, templateHash } from '../workflows/library.ts'

const { values: args, positionals } = parseArgs({
	allowPositionals: true,
	options: { 'all': { type: 'boolean' }, 'image': { type: 'string' }, 'ocr-image': { type: 'string' }, 'media-image': { type: 'string' }, 'keep': { type: 'boolean' }, 'search': { type: 'string', multiple: true, default: [] } },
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
	'ntfy': {},
	'S3-compatible': {},
	'Paperless-ngx': {},
	'Immich': {},
}

const plan = []
const skipped = []
let upToDate = 0
/** A first capture's plan, shaped like the result.json it will become. */
function firstCapture(template, spec) {
	const configuration = Object.entries(spec.connections ?? {}).map(([key, service]) => {
		const resource = template.resources.find(r => r.key === key && r.type === 'connection')
		if (!resource) throw new Error(`capture.json names connection "${key}", which the template doesn't have.`)
		return { label: resource.name, value: service }
	})
	const notes = Object.entries(spec.notes ?? {}).map(([label, value]) => ({ label, value }))
	return { configuration: [...configuration, ...notes], input: spec.input }
}

const exampleFile = (slug, f) => join(library, slug, 'example', f)
for (const slug of readdirSync(library).filter(d => existsSync(exampleFile(d, 'result.json')) || existsSync(exampleFile(d, 'capture.json'))).sort()) {
	if (positionals.length && !positionals.includes(slug)) continue
	const template = JSON.parse(readFileSync(join(library, slug, 'template.json'), 'utf8'))
	const first = !existsSync(exampleFile(slug, 'result.json'))
	const result = first
		? firstCapture(template, JSON.parse(readFileSync(exampleFile(slug, 'capture.json'), 'utf8')))
		: JSON.parse(readFileSync(exampleFile(slug, 'result.json'), 'utf8'))
	const reason = first ? 'it has no example yet' : args.all || positionals.length ? 'asked for' : outOfDate(slug, template, result)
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
const needs = service => plan.some(p => Object.values(p.capture.services).includes(service))
const needsOcr = needs('Avenvail OCR')
const needsMedia = plan.some(p => 'Media worker' in p.capture.notes)
const templateSlugs = Object.fromEntries(readdirSync(library).filter(d => existsSync(join(library, d, 'template.json')))
	.map(d => [JSON.parse(readFileSync(join(library, d, 'template.json'), 'utf8')).name, d]))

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

async function waitFor(url, headers = {}, ok = res => res.ok) {
	for (let i = 0; i < 300; i++) {
		const res = await fetch(url, { headers }).catch(() => null)
		if (res && ok(res)) return res
		await new Promise(r => setTimeout(r, 1000))
	}
	throw new Error(`${url} didn't come up within 5 minutes.`)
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
const mediaToken = randomBytes(24).toString('base64url')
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

	let mediaNote
	if (needsMedia) {
		const mediaImage = args['media-image'] ?? 'avenvail-media-examples'
		if (!args['media-image']) {
			console.log('Building the media worker...')
			if (spawnSync('docker', ['build', '-f', 'workers/media/Dockerfile', '-t', mediaImage, '.'], { cwd: repo, stdio: 'inherit' }).status !== 0) throw new Error('The media worker didn\'t build.')
		}
		const mediaPort = await freePort()
		containers.push(docker('run', '-d', '--rm', '--network', network, '--network-alias', 'avenvail-media', '-p', `127.0.0.1:${mediaPort}:8080`, '-e', `MEDIA_TOKEN=${mediaToken}`, mediaImage))
		const manifest = await (await waitFor(`http://127.0.0.1:${mediaPort}/v1/manifest`, { Authorization: `Bearer ${mediaToken}` })).json()
		mediaNote = `Avenvail Media, ${manifest.engine}`
	}

	/** Starts a container on the network under an alias, publishing one port on localhost when given. */
	const start = async (alias, image, { port: inner, env = {}, cmd = [] } = {}) => {
		const outer = inner && await freePort()
		containers.push(docker('run', '-d', '--rm', '--network', network, '--network-alias', alias, ...(inner ? ['-p', `127.0.0.1:${outer}:${inner}`] : []),
			...Object.entries(env).flatMap(([k, v]) => ['-e', `${k}=${v}`]), image, ...cmd))
		return outer && `http://127.0.0.1:${outer}`
	}
	// Local stand-ins for the services examples send to, each noted with the version it ran.
	const local = {}
	if (needs('ntfy')) {
		await waitFor(`${await start('ntfy', 'binwiederhier/ntfy', { port: 80, cmd: ['serve'] })}/v1/health`)
		local.ntfy = { url: 'http://ntfy', note: `${docker('image', 'inspect', 'binwiederhier/ntfy', '--format', '{{index .Config.Labels "org.opencontainers.image.version"}}')} (self-hosted)` }
	}
	if (needs('S3-compatible')) {
		const url = await start('s3', 'chrislusf/seaweedfs', { port: 8333, cmd: ['server', '-s3', '-dir=/data'] })
		await waitFor(`${url}/avenvail-backup`, {}, res => res.status < 500)
		await fetch(`${url}/avenvail-backup`, { method: 'PUT' })
		local.s3 = { note: `SeaweedFS ${docker('exec', containers.at(-1), 'weed', 'version').match(/\d+\.\d+/)?.[0]}` }
	}
	if (needs('Paperless-ngx')) {
		await start('paperless-redis', 'redis:7')
		const url = await start('paperless', 'ghcr.io/paperless-ngx/paperless-ngx:latest', { port: 8000, env: {
			PAPERLESS_REDIS: 'redis://paperless-redis:6379', PAPERLESS_BIND_ADDR: '0.0.0.0', PAPERLESS_SECRET_KEY: randomBytes(32).toString('base64url'),
			PAPERLESS_ADMIN_USER: 'maya', PAPERLESS_ADMIN_PASSWORD: password,
		} })
		await waitFor(`${url}/api/`, {}, res => res.status === 401 || res.ok)
		const { token } = await (await fetch(`${url}/api/token/`, { method: 'POST', body: new URLSearchParams({ username: 'maya', password }) })).json()
		const version = (await fetch(`${url}/api/tags/?page_size=1`, { headers: { Authorization: `Token ${token}` } })).headers.get('x-version')
		local.paperless = { token, note: version }
	}
	if (needs('Immich')) {
		await start('immich-db', 'ghcr.io/immich-app/postgres:14-vectorchord0.4.3-pgvectors0.2.0', { env: { POSTGRES_PASSWORD: password, POSTGRES_USER: 'postgres', POSTGRES_DB: 'immich' } })
		await start('immich-valkey', 'valkey/valkey:8')
		const url = await start('immich', 'ghcr.io/immich-app/immich-server:release', { port: 2283, env: {
			DB_HOSTNAME: 'immich-db', DB_USERNAME: 'postgres', DB_PASSWORD: password, DB_DATABASE_NAME: 'immich', REDIS_HOSTNAME: 'immich-valkey', IMMICH_MACHINE_LEARNING_ENABLED: 'false',
		} })
		await waitFor(`${url}/api/server/ping`)
		const json = { 'Content-Type': 'application/json' }
		await fetch(`${url}/api/auth/admin-sign-up`, { method: 'POST', headers: json, body: JSON.stringify({ email: 'maya@example.com', password, name: 'Maya' }) })
		const { accessToken } = await (await fetch(`${url}/api/auth/login`, { method: 'POST', headers: json, body: JSON.stringify({ email: 'maya@example.com', password }) })).json()
		const key = await (await fetch(`${url}/api/api-keys`, { method: 'POST', headers: { ...json, Authorization: `Bearer ${accessToken}` }, body: JSON.stringify({ name: 'Avenvail', permissions: ['all'] }) })).json()
		const v = await (await fetch(`${url}/api/server/version`)).json()
		local.immich = { key: key.secret, note: `${v.major}.${v.minor}.${v.patch}` }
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
	if (needsMedia) {
		const typeId = 'avenvail.media.worker'
		await call('/api/v1/connections/', { typeId, presetId: 'avenvail-media', name: 'Avenvail Media', allowPrivateNetwork: true, settings: { ...preset(typeId, 'avenvail-media'), apiKey: mediaToken } })
	}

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
			else if (service === 'ntfy') {
				await call('/api/v1/connections/', { typeId: 'avenvail.notifications.ntfy', name, allowPrivateNetwork: true, settings: { url: local.ntfy.url, topic: 'avenvail-examples' } })
			}
			else if (service === 'S3-compatible') {
				await call('/api/v1/connections/', { typeId: 'avenvail.s3.bucket', presetId: 's3', name, allowPrivateNetwork: true, settings: {
					endpoint: 'http://s3:8333', bucket: 'avenvail-backup', accessKeyId: 'examples', secretAccessKey: randomBytes(12).toString('hex'), addressStyle: 'path',
				} })
			}
			else if (service === 'Paperless-ngx') {
				await call('/api/v1/connections/', { typeId: 'avenvail.paperless.server', name, allowPrivateNetwork: true, settings: { url: 'http://paperless:8000', token: local.paperless.token } })
			}
			else if (service === 'Immich') {
				await call('/api/v1/connections/', { typeId: 'avenvail.immich.server', name, allowPrivateNetwork: true, settings: { url: 'http://immich:2283', apiKey: local.immich.key } })
			}
			else {
				const typeId = 'avenvail.ocr.worker'
				await call('/api/v1/connections/', { typeId, presetId: 'avenvail-ocr', name, allowPrivateNetwork: true, settings: { ...preset(typeId, 'avenvail-ocr'), apiKey: ocrToken } })
			}
			connections.push('--connection', `${key}=${name}`)
		}
		const notes = { ...capture.notes, ...(ocrNote && 'OCR engine' in capture.notes && { 'OCR engine': ocrNote }), ...(mediaNote && 'Media worker' in capture.notes && { 'Media worker': mediaNote }) }
		for (const [label, service] of [['ntfy', local.ntfy], ['S3 server', local.s3], ['Paperless-ngx', local.paperless], ['Immich', local.immich]]) {
			if (service && label in notes) notes[label] = service.note
		}
		const input = result.input
		const failsIn = input.failedIn && templateSlugs[input.failedIn]
		console.log(`\n${slug}`)
		const run = spawnSync(process.execPath, [
			join(import.meta.dirname, 'capture-example.mjs'), slug, '--url', base, '--user', 'maya',
			'--file', input.file, '--name', input.name, '--type', input.type, ...connections,
			...(input.paste ? ['--paste'] : []), ...(input.tag ? ['--tag', input.tag] : []), ...(input.field ? ['--field', input.field] : []),
			...(input.folder ? ['--folder', input.folder] : []), ...(failsIn ? ['--fails-in', failsIn] : []),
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
