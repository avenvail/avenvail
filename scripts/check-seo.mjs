import { access, readFile, readdir } from 'node:fs/promises'
import { join, relative } from 'node:path'

const args = process.argv.slice(2)
const drafts = args.includes('--drafts')
const [root, siteUrl] = args.filter(a => a !== '--drafts')
if (!root || !siteUrl) {
	console.error('Usage: node scripts/check-seo.mjs <build dir> <site url> [--drafts]')
	process.exit(2)
}

const problems = []
const spaFallbacks = ['/200', '/404']
const exists = path => access(join(root, path)).then(() => true, () => false)

async function htmlFiles(dir) {
	const entries = await readdir(dir, { withFileTypes: true })
	const files = await Promise.all(entries.map(e => e.isDirectory() ? htmlFiles(join(dir, e.name)) : e.name.endsWith('.html') ? [join(dir, e.name)] : []))
	return files.flat()
}

function pathOf(file) {
	const path = `/${relative(root, file).replaceAll('\\', '/')}`.replace(/index\.html$/, '').replace(/\.html$/, '')
	return path.length > 1 ? path.replace(/\/$/, '') : '/'
}

const attr = (html, pattern) => html.match(pattern)?.[1]?.replace(/&amp;/g, '&').trim()

const pages = new Map()
for (const file of await htmlFiles(root)) {
	const html = await readFile(file, 'utf8')
	const path = pathOf(file)
	if (spaFallbacks.includes(path) || /<meta http-equiv="refresh"/i.test(html)) continue
	const canonicals = [...html.matchAll(/<link[^>]*rel="canonical"[^>]*>/g)].map(m => attr(m[0], /href="([^"]*)"/))
	pages.set(path, {
		title: attr(html, /<title>([^<]*)<\/title>/),
		description: attr(html, /<meta name="description" content="([^"]*)"/),
		canonicals,
		ogUrl: attr(html, /<meta property="og:url" content="([^"]*)"/),
		robots: attr(html, /<meta name="robots" content="([^"]*)"/),
	})
}

const expected = path => `${siteUrl}${path === '/' ? '/' : path}`
for (const field of ['title', 'description']) {
	const seen = new Map()
	for (const [path, page] of pages) {
		if (!page[field]) problems.push(`${path}: no ${field}`)
		else if (seen.has(page[field])) problems.push(`${path}: same ${field} as ${seen.get(page[field])}`)
		else seen.set(page[field], path)
	}
}
for (const [path, page] of pages) {
	if (page.canonicals.length !== 1) problems.push(`${path}: ${page.canonicals.length} canonical links`)
	else if (page.canonicals[0] !== expected(path)) problems.push(`${path}: canonical ${page.canonicals[0]}, expected ${expected(path)}`)
	if (page.ogUrl && page.ogUrl !== expected(path)) problems.push(`${path}: og:url ${page.ogUrl}, expected ${expected(path)}`)
	page.noindex = !!page.robots && /noindex/.test(page.robots)
	if (page.noindex && !drafts) problems.push(`${path}: robots meta is ${page.robots}`)
}

if (!await exists('404.html')) problems.push('no 404.html, so missing pages would not return 404')

const robots = await readFile(join(root, 'robots.txt'), 'utf8').catch(() => '')
if (!robots) problems.push('no robots.txt')
if (/^Disallow:\s*\/\s*$/m.test(robots)) problems.push('robots.txt blocks the whole site')
if (!robots.includes(`Sitemap: ${siteUrl}/sitemap.xml`)) problems.push(`robots.txt does not name ${siteUrl}/sitemap.xml`)

const headers = await readFile(join(root, '_headers'), 'utf8').catch(() => '')
if (!/^https:\/\/:\w+\.:\w+\.workers\.dev\/\*\s*\n\s+X-Robots-Tag: noindex/m.test(headers)) problems.push('_headers does not send noindex on workers.dev hostnames')

const sitemap = await readFile(join(root, 'sitemap.xml'), 'utf8').catch(() => '')
if (!sitemap) problems.push('no sitemap.xml')
const listed = new Set()
for (const [, entry] of sitemap.matchAll(/<url>([\s\S]*?)<\/url>/g)) {
	const loc = attr(entry, /<loc>([^<]*)<\/loc>/) ?? ''
	const lastmod = attr(entry, /<lastmod>([^<]*)<\/lastmod>/)
	if (!loc.startsWith(siteUrl)) {
		problems.push(`sitemap: ${loc} is not on ${siteUrl}`)
		continue
	}
	const path = loc.slice(siteUrl.length) || '/'
	if (listed.has(path)) problems.push(`sitemap: ${loc} listed twice`)
	listed.add(path)
	if (loc !== expected(path)) problems.push(`sitemap: ${loc} is not canonical (${expected(path)})`)
	if (!pages.has(path)) problems.push(`sitemap: ${loc} is not a page`)
	else if (pages.get(path).noindex) problems.push(`sitemap: ${loc} is a noindex draft`)
	if (lastmod && Number.isNaN(Date.parse(lastmod))) problems.push(`sitemap: ${loc} has lastmod ${lastmod}`)
}
for (const [path, page] of pages) {
	if (!listed.has(path) && !page.noindex) problems.push(`sitemap: ${expected(path)} missing`)
}

if (problems.length) {
	console.error(problems.join('\n'))
	process.exit(1)
}
const noindex = [...pages.values()].filter(p => p.noindex).length
console.log(`SEO checks passed for ${pages.size} pages${drafts ? `, ${noindex} of them noindex drafts kept out of the sitemap` : ''}.`)
