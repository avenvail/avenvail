import { access, readFile, readdir } from 'node:fs/promises'
import { join, relative } from 'node:path'

const root = process.argv[2] ?? new URL('../.output/public/', import.meta.url).pathname
const redirects = (await readFile(join(root, '_redirects'), 'utf8').catch(() => ''))
	.split('\n').filter(Boolean).map(line => line.split(' ')[0])

async function htmlFiles(dir) {
	const entries = await readdir(dir, { withFileTypes: true })
	const files = await Promise.all(entries.map(e => e.isDirectory() ? htmlFiles(join(dir, e.name)) : e.name.endsWith('.html') ? [join(dir, e.name)] : []))
	return files.flat()
}

function pathOf(file) {
	const path = `/${relative(root, file)}`.replace(/index\.html$/, '').replace(/\.html$/, '')
	return path.length > 1 ? path.replace(/\/$/, '') : '/'
}

const problems = []
const broken = /^(undefined|null|NaN|\[object \w+\])?$/
const spaFallbacks = ['/200', '/404']

const pages = new Map()
for (const file of await htmlFiles(root)) {
	const html = await readFile(file, 'utf8')
	if (/<meta http-equiv="refresh"/i.test(html)) continue
	const path = pathOf(file)
	const title = html.match(/<title>([^<]*)<\/title>/)?.[1]?.trim()
	const description = html.match(/<meta name="description" content="([^"]*)"/)?.[1]?.trim()
	if (!spaFallbacks.includes(path)) {
		if (broken.test(title ?? '')) problems.push(`${path}: bad title "${title ?? ''}"`)
		if (broken.test(description ?? '')) problems.push(`${path}: bad description "${description ?? ''}"`)
	}
	const ids = new Set([...html.matchAll(/\sid="([^"]+)"/g)].map(m => m[1]))
	const main = html.match(/<main[\s\S]*<\/main>/)?.[0] ?? ''
	const links = [...main.matchAll(/<a[^>]*\shref="([^"]+)"/g)].map(m => m[1].replace(/&amp;/g, '&'))
	const prose = main.replace(/<(pre|code)\b[\s\S]*?<\/\1>/g, '')
	for (const m of prose.matchAll(/>(?:<!--[^>]*-->)*\s*(undefined|NaN|\[object \w+\])\s*(?:<!--[^>]*-->)*</g)) problems.push(`${path}: renders "${m[1]}"`)
	for (const m of prose.matchAll(/>\s*(::[a-z][\w-]*)/g)) problems.push(`${path}: unrendered component "${m[1]}"`)
	for (const [a, href] of main.matchAll(/<a\b[^>]*\shref="(https?:[^"]+)"[^>]*>/g)) {
		if (!/\starget="_blank"/.test(a) || !/\srel="[^"]*\bnoopener\b[^"]*"/.test(a)) problems.push(`${path}: external link ${href} does not open in a new tab`)
	}
	for (const tag of main.matchAll(/<([a-z]+-[\w-]+)[\s>]/g)) problems.push(`${path}: unresolved component <${tag[1]}>`)
	pages.set(path, { ids, links })
}

for (const [path, { links }] of pages) {
	for (const href of links) {
		if (/^(https?:|mailto:)/.test(href)) continue
		const [target, hash] = href.split('#')
		const to = target ? target.replace(/\/$/, '') || '/' : path
		if (redirects.includes(to)) {
			problems.push(`${path}: links to redirected ${href}`)
			continue
		}
		const page = pages.get(to)
		if (!page && !hash && /\.[a-z0-9]+$/i.test(to) && await access(join(root, to)).then(() => true, () => false)) continue
		if (!page) problems.push(`${path}: missing page ${href}`)
		else if (hash && !page.ids.has(decodeURIComponent(hash))) problems.push(`${path}: missing anchor ${href}`)
	}
}

if (problems.length) {
	console.error(problems.join('\n'))
	process.exit(1)
}
console.log(`Checked ${pages.size} pages.`)
