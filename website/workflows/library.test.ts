import assert from 'node:assert/strict'
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { describe, it } from 'node:test'
import { loadLibrary, parsePage, relatedPages } from './library.ts'
import type { Problem } from './library.ts'

const libraryRoot = resolve(import.meta.dirname, '../../workflow-library')
const steps = JSON.parse(readFileSync(resolve(import.meta.dirname, '../../docs-site/data/steps.json'), 'utf8'))

const page = (body: string, front = 'title: Test') => `---\n${front}\n---\n\n${body}`

describe('parsePage', () => {
	it('keeps sections as text blocks', () => {
		const problems: Problem[] = []
		const result = parsePage(page('## The problem\n\nOne **two** `three` [docs](https://docs.avenvail.dev).\n\n## Make it yours\n\n- A\n- B'), 'x', problems)
		assert.deepEqual(problems, [])
		assert.deepEqual(result?.problem, [{ type: 'p', content: [{ text: 'One ' }, { text: 'two', strong: true }, { text: ' ' }, { text: 'three', code: true }, { text: ' ' }, { text: 'docs', href: 'https://docs.avenvail.dev' }, { text: '.' }] }])
		assert.equal(result?.makeItYours[0]?.type, 'ul')
	})

	it('never passes HTML through', () => {
		const problems: Problem[] = []
		parsePage(page('## The problem\n\n<script>alert(1)</script>\n\nText <img src=x onerror=alert(1)>'), 'x', problems)
		assert.ok(problems.length >= 2)
		assert.ok(problems.every(p => p.blocking))
	})

	it('refuses links that are not https or site paths', () => {
		const problems: Problem[] = []
		parsePage(page('## The problem\n\n[x](javascript:alert(1))'), 'x', problems)
		assert.match(problems[0]!.message, /https/)
	})

	it('refuses unknown sections and front matter', () => {
		const problems: Problem[] = []
		parsePage(page('## Features\n\nText', 'title: Test\nauthor: someone'), 'x', problems)
		assert.ok(problems.some(p => /Unknown section "Features"/.test(p.message)))
		assert.ok(problems.some(p => /Unknown front matter "author"/.test(p.message)))
	})
})

describe('loadLibrary', () => {
	it('loads every template in the repository without blocking problems', () => {
		const { pages, problems } = loadLibrary(libraryRoot, steps)
		assert.deepEqual(problems.filter(p => p.blocking), [])
		assert.ok(pages.length > 0)
		for (const p of pages) assert.ok(p.overview.length > 0, `${p.slug} has no overview`)
	})

	it('publishes a page only with a problem, two ways to make it yours and a verified example', () => {
		const dir = mkdtempSync(join(tmpdir(), 'library-'))
		try {
			cpSync(libraryRoot, dir, { recursive: true })
			const slug = 'make-images-searchable'
			const published = loadLibrary(dir, steps).pages.find(p => p.slug === slug)!
			assert.equal(published.published, !!published.example)

			rmSync(join(dir, slug, 'example'), { recursive: true, force: true })
			const { pages, problems } = loadLibrary(dir, steps)
			assert.equal(pages.find(p => p.slug === slug)?.published, false)
			assert.ok(problems.some(p => p.slug === slug && !p.blocking && /verified example/.test(p.message)))
		}
		finally {
			rmSync(dir, { recursive: true, force: true })
		}
	})

	it('requires a licence for every example file', () => {
		const dir = mkdtempSync(join(tmpdir(), 'library-'))
		try {
			cpSync(libraryRoot, dir, { recursive: true })
			const example = join(dir, 'make-images-searchable', 'example')
			writeFileSync(join(example, 'extra.png'), 'x')
			const { problems } = loadLibrary(dir, steps)
			assert.ok(problems.some(p => p.blocking && /extra\.png needs source/.test(p.message)))
		}
		finally {
			rmSync(dir, { recursive: true, force: true })
		}
	})

	it('derives AI, trigger and integrations from the catalog', () => {
		const { pages } = loadLibrary(libraryRoot, steps)
		const ocr = pages.find(p => p.slug === 'make-images-searchable')!
		assert.equal(ocr.ai, 'none')
		assert.deepEqual(ocr.integrations, ['ocr'])
		assert.equal(ocr.trigger.name, 'File uploaded')
		const summaries = pages.find(p => p.slug === 'send-upload-summaries')!
		assert.equal(summaries.ai, 'required')
		assert.deepEqual(summaries.integrations.sort(), ['ai', 'notify'])
	})
})

describe('relatedPages', () => {
	it('puts named pages first and leaves out the page itself', () => {
		const { pages } = loadLibrary(libraryRoot, steps)
		const receipts = pages.find(p => p.slug === 'extract-receipt-details')!
		const related = relatedPages(receipts, pages)
		assert.equal(related[0], 'sort-and-tag-screenshots')
		assert.ok(!related.includes(receipts.slug))
		assert.ok(related.length <= 3)
	})
})
