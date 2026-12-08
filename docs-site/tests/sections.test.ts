import assert from 'node:assert/strict'
import { readdirSync, readFileSync } from 'node:fs'
import { join, relative } from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { collapsesGroups, docsSections, sectionNavigation, sectionOf, sectionPages, surroundOf } from '../app/utils/docsSections.ts'
import type { NavItem } from '../app/utils/docsSections.ts'
import { routeOf } from '../sitemap.ts'

const contentDir = fileURLToPath(new URL('../content', import.meta.url))
const outsideSections = ['/', '/comparisons']

function markdownFiles(dir: string): string[] {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name)
		if (entry.isDirectory()) return markdownFiles(path)
		return entry.name.endsWith('.md') ? [path] : []
	})
}

function navigationTitle(file: string) {
	const frontmatter = readFileSync(file, 'utf8').split('---')[1] ?? ''
	return frontmatter.match(/^ {2}title: (.+)$/m)?.[1] ?? frontmatter.match(/^title: (.+)$/m)?.[1] ?? ''
}

function buildNavigation(): NavItem[] {
	const files = markdownFiles(contentDir).map(file => relative(contentDir, file)).sort()
	const dirs = new Map<string, NavItem>()
	const root: NavItem[] = []
	for (const file of files) {
		const path = routeOf(file)
		const item = { title: navigationTitle(join(contentDir, file)), path }
		if (!file.includes('/')) {
			root.push(item)
			continue
		}
		const dir = `/${path.split('/')[1]}`
		if (!dirs.has(dir)) {
			const folder = { title: dir, path: dir, children: [] }
			dirs.set(dir, folder)
			root.push(folder)
		}
		dirs.get(dir)!.children!.push(item)
	}
	return root
}

const navigation = buildNavigation()
const pages = markdownFiles(contentDir).map(file => routeOf(relative(contentDir, file)))

test('every page belongs to exactly one section, apart from the exceptions', () => {
	for (const path of pages) {
		if (outsideSections.some(prefix => prefix === '/' ? path === '/' : path === prefix || path.startsWith(`${prefix}/`))) {
			assert.equal(sectionOf(path), undefined, path)
			continue
		}
		const owners = docsSections.filter(section => sectionPages(section, navigation).some(page => page.path === path))
		assert.equal(owners.length, 1, `${path} is in ${owners.length} sections`)
		assert.equal(sectionOf(path)?.id, owners[0]!.id, path)
	}
})

test('every section landing page exists and belongs to its section', () => {
	for (const section of docsSections) {
		assert.ok(pages.includes(section.to), section.to)
		assert.equal(sectionOf(section.to)?.id, section.id)
		assert.equal(sectionPages(section, navigation)[0]?.path, section.to)
	}
})

test('Guides shows as one link that stays active on every guide', () => {
	const automate = docsSections.find(section => section.id === 'automate')!
	const guides = sectionNavigation(automate, navigation, '/guides/discord-notifications').find(item => item.path === '/guides')
	assert.deepEqual(guides, { title: '/guides', path: '/guides', active: true })
	assert.equal(sectionNavigation(automate, navigation, '/automations').find(item => item.path === '/guides')?.active, false)
})

test('a section with one folder lists its pages without a group', () => {
	const reference = docsSections.find(section => section.id === 'reference')!
	const items = sectionNavigation(reference, navigation, '/reference/steps')
	assert.ok(items.every(item => !item.children))
	assert.ok(items.some(item => item.path === '/reference/steps'))
})

test('long sections collapse their groups and short ones do not', () => {
	const byId = Object.fromEntries(docsSections.map(section => [section.id, collapsesGroups(section, navigation)]))
	assert.equal(byId.use, true)
	assert.equal(byId.reference, false)
	assert.equal(byId.contribute, false)
})

test('previous and next stay inside the section', () => {
	const [, next] = surroundOf('/getting-started/updating', navigation)
	assert.equal(sectionOf(next!.path)?.id, 'use')
	const [previous] = surroundOf('/integrations', navigation)
	assert.equal(previous, null)
	const [, afterOverview] = surroundOf('/integrations', navigation)
	assert.equal(afterOverview?.path, '/connections')
})
