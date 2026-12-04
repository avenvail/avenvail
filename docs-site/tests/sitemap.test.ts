import assert from 'node:assert/strict'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { routeOf, sitemapUrls } from '../sitemap.ts'

test('routeOf drops order prefixes and index files', () => {
	assert.equal(routeOf('index.md'), '/')
	assert.equal(routeOf('1.getting-started/1.index.md'), '/getting-started')
	assert.equal(routeOf('1.getting-started/3.sharex.md'), '/getting-started/sharex')
	assert.equal(routeOf('3.automations/05.branching.md'), '/automations/branching')
	assert.equal(routeOf('99.comparisons/2.zipline.md'), '/comparisons/zipline')
})

test('sitemapUrls lists every page once, with extra routes', () => {
	const urls = sitemapUrls(fileURLToPath(new URL('../content', import.meta.url)), ['/api'])
	const locs = urls.map(url => url.loc)
	assert.equal(new Set(locs).size, locs.length)
	assert.ok(locs.includes('/'))
	assert.ok(locs.includes('/api'))
	assert.ok(locs.includes('/getting-started/sharex'))
	for (const url of urls) {
		if (url.lastmod) assert.ok(!Number.isNaN(Date.parse(url.lastmod)))
	}
})
