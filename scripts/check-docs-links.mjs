import { readdirSync, readFileSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'

const repo = fileURLToPath(new URL('..', import.meta.url))
const content = join(repo, 'docs-site/content')
const frontend = join(repo, 'frontend')

const walk = dir => readdirSync(dir, { withFileTypes: true }).flatMap(e => e.isDirectory() ? walk(join(dir, e.name)) : [join(dir, e.name)])
const stripOrder = segment => segment.replace(/^\d+\./, '').replace(/\.md$/, '')
const slug = heading => heading.trim().toLowerCase().replace(/[^\w\s-]/g, '').replace(/\s+/g, '-')

const pages = new Map()
for (const file of walk(content).filter(f => f.endsWith('.md'))) {
	const segments = file.slice(content.length + 1).split(/[\\/]/).map(stripOrder)
	if (segments.at(-1) === 'index')
		segments.pop()
	pages.set(`/${segments.join('/')}`, new Set([...readFileSync(file, 'utf8').matchAll(/^#{2,4} (.+)$/gm)].map(m => slug(m[1]))))
}

const links = new Map()
const add = (link, file) => links.set(link, [...(links.get(link) ?? []), file.slice(repo.length)])
for (const file of walk(join(frontend, 'app')).filter(f => /\.(vue|ts)$/.test(f))) {
	const source = readFileSync(file, 'utf8')
	for (const m of source.matchAll(/<AppDocsLink[^>]*?\spath="([^"]+)"/g)) add(m[1], file)
	for (const m of source.matchAll(/<AppSectionHeader[^>]*?\sdocs="([^"]+)"/g)) add(m[1], file)
	for (const m of source.matchAll(/docs\('([^']+)'\)/g)) add(m[1], file)
}
const locale = join(frontend, 'i18n/locales/en.json')
for (const m of JSON.stringify(JSON.parse(readFileSync(locale, 'utf8'))).matchAll(/"docs":"(\/[^"]*)"/g)) add(m[1], locale)

const problems = []
for (const [link, files] of links) {
	const [path, anchor] = link.split('#')
	if (!pages.has(path))
		problems.push(`${link}: no docs page at ${path} (${files.join(', ')})`)
	else if (anchor && !pages.get(path).has(anchor))
		problems.push(`${link}: no heading #${anchor} on ${path} (${files.join(', ')})`)
}

if (links.size === 0)
	problems.push('Found no docs links in frontend/; the patterns in this script may be out of date.')

if (problems.length) {
	console.error(`Docs links from the app that don't resolve:\n${problems.map(p => `  ${p}`).join('\n')}`)
	process.exit(1)
}
console.log(`${links.size} docs links from the app resolve.`)
