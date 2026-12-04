import { redirects } from '../docs-site/redirects.ts'

const sites = ['https://avenvail.dev', 'https://docs.avenvail.dev']
const apexRedirects = ['https://www.avenvail.dev', 'https://avenvail.com', 'https://www.avenvail.com']
const extraHosts = process.argv.slice(2).filter(arg => arg.startsWith('https://')).map(url => url.replace(/\/$/, ''))

const problems = []
const warnings = []
let requests = 0

async function get(url) {
	requests++
	const response = await fetch(url, { redirect: 'manual', headers: { 'user-agent': 'avenvail-seo-check' } })
	const body = response.headers.get('content-type')?.includes('text/') ? await response.text() : ''
	return { status: response.status, location: response.headers.get('location'), robots: response.headers.get('x-robots-tag') ?? '', body }
}

async function inBatches(items, size, run) {
	for (let i = 0; i < items.length; i += size) await Promise.all(items.slice(i, i + size).map(run))
}

const canonicalOf = html => html.match(/<link[^>]*rel="canonical"[^>]*href="([^"]*)"/)?.[1]
const metaRobots = html => html.match(/<meta name="robots" content="([^"]*)"/)?.[1] ?? ''

for (const site of sites) {
	const robots = await get(`${site}/robots.txt`)
	if (robots.status !== 200) problems.push(`${site}/robots.txt: status ${robots.status}`)
	else if (/^Disallow:\s*\/\s*$/m.test(robots.body)) problems.push(`${site}/robots.txt blocks the whole site`)

	const missing = await get(`${site}/this-page-does-not-exist-${Date.now()}`)
	if (missing.status !== 404) problems.push(`${site}: a made-up path returned ${missing.status}, not 404`)

	const sitemap = await get(`${site}/sitemap.xml`)
	if (sitemap.status !== 200) {
		problems.push(`${site}/sitemap.xml: status ${sitemap.status}`)
		continue
	}
	const locs = [...sitemap.body.matchAll(/<loc>([^<]*)<\/loc>/g)].map(m => m[1])
	await inBatches(locs, 8, async (loc) => {
		const page = await get(loc)
		if (page.status !== 200) return problems.push(`${loc}: status ${page.status}${page.location ? ` to ${page.location}` : ''}`)
		if (/noindex/.test(page.robots) || /noindex/.test(metaRobots(page.body))) problems.push(`${loc}: noindex`)
		const canonical = canonicalOf(page.body)
		if (canonical !== loc) problems.push(`${loc}: canonical is ${canonical ?? 'missing'}`)
	})
}

await inBatches(apexRedirects, 3, async (host) => {
	const response = await get(`${host}/redirect-check?a=1`)
	if (response.status !== 301 || response.location !== 'https://avenvail.dev/redirect-check?a=1')
		problems.push(`${host}: ${response.status} to ${response.location ?? 'nowhere'}, expected 301 to https://avenvail.dev/redirect-check?a=1`)
})

await inBatches(Object.entries(redirects), 8, async ([from, to]) => {
	const response = await get(`https://docs.avenvail.dev${from}?a=1`)
	const target = response.location && new URL(response.location, 'https://docs.avenvail.dev')
	if (response.status !== 301 || target?.pathname !== to) problems.push(`docs ${from}: ${response.status} to ${response.location ?? 'nowhere'}, expected 301 to ${to}`)
	else if (target.search !== '?a=1') warnings.push(`docs ${from}: redirect drops the query string`)
})

const slash = await get('https://docs.avenvail.dev/getting-started/installation/')
if (slash.status < 300 || slash.status > 308 || !slash.location?.endsWith('/getting-started/installation'))
	problems.push(`docs trailing slash: ${slash.status} to ${slash.location ?? 'nowhere'}, expected a redirect to /getting-started/installation`)

for (const site of sites) {
	const home = await get(`${site}/`)
	if (/noindex/.test(home.robots)) problems.push(`${site}: production sends X-Robots-Tag ${home.robots}`)
}
for (const host of extraHosts) {
	const home = await get(`${host}/`)
	if (home.status === 200 && !/noindex/.test(home.robots)) problems.push(`${host}: no X-Robots-Tag noindex`)
}

if (warnings.length) console.warn(warnings.join('\n'))
if (problems.length) {
	console.error(problems.join('\n'))
	process.exit(1)
}
console.log(`Deployed SEO checks passed (${requests} requests).`)
