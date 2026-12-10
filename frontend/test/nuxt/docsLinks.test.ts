// @vitest-environment node
import { readdirSync, readFileSync, statSync } from 'node:fs'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

const frontend = fileURLToPath(new URL('../..', import.meta.url))
const content = join(frontend, '../docs-site/content')

function walk(dir: string): string[] {
	return readdirSync(dir).flatMap((name) => {
		const path = join(dir, name)
		return statSync(path).isDirectory() ? walk(path) : [path]
	})
}

const stripOrder = (segment: string) => segment.replace(/^\d+\./, '').replace(/\.md$/, '')
const slug = (heading: string) => heading.trim().toLowerCase().replace(/[^\w\s-]/g, '').replace(/\s+/g, '-')

const pages = new Map<string, Set<string>>()
for (const file of walk(content).filter(f => f.endsWith('.md'))) {
	const segments = file.slice(content.length + 1).split(/[\\/]/).map(stripOrder)
	if (segments.at(-1) === 'index')
		segments.pop()
	const anchors = new Set([...readFileSync(file, 'utf8').matchAll(/^#{2,4} (.+)$/gm)].map(m => slug(m[1]!)))
	pages.set(`/${segments.join('/')}`, anchors)
}

function linkedPaths() {
	const found = new Set<string>()
	for (const file of walk(join(frontend, 'app')).filter(f => /\.(vue|ts)$/.test(f))) {
		const source = readFileSync(file, 'utf8')
		for (const m of source.matchAll(/<AppDocsLink[^>]*?\spath="([^"]+)"/g)) found.add(m[1]!)
		for (const m of source.matchAll(/<AppSectionHeader[^>]*?\sdocs="([^"]+)"/g)) found.add(m[1]!)
		for (const m of source.matchAll(/docs\('([^']+)'\)/g)) found.add(m[1]!)
	}
	const strings = JSON.stringify(JSON.parse(readFileSync(join(frontend, 'i18n/locales/en.json'), 'utf8')))
	for (const m of strings.matchAll(/"docs":"(\/[^"]*)"/g)) found.add(m[1]!)
	return [...found]
}

describe('docs links', () => {
	it('finds the links it checks', () => {
		expect(linkedPaths()).toEqual(expect.arrayContaining(['/self-hosting/configuration#storage', '/self-hosting/single-sign-on']))
	})

	it.each(linkedPaths())('%s exists on the docs site', (link) => {
		const [path, anchor] = link.split('#') as [string, string | undefined]
		expect(pages.has(path), `no docs page at ${path}`).toBe(true)
		if (anchor)
			expect([...pages.get(path)!], `no heading #${anchor} on ${path}`).toContain(anchor)
	})
})
