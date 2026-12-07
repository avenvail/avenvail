import assert from 'node:assert/strict'
import { cpSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { describe, it } from 'node:test'
import { fileHash, imageSize, loadLibrary, outputProblem, parsePage, relatedPages, requirementOf, templateHash } from './library.ts'
import type { Problem } from './library.ts'

const libraryRoot = resolve(import.meta.dirname, '../../workflow-library')
const steps = JSON.parse(readFileSync(resolve(import.meta.dirname, '../../docs-site/data/steps.json'), 'utf8'))

const page = (body: string, front = 'title: Test') => `---\n${front}\n---\n\n${body}`

describe('parsePage', () => {
	it('keeps sections as text blocks', () => {
		const problems: Problem[] = []
		const result = parsePage(page('One **two** `three` [docs](https://docs.avenvail.dev).\n\n## Make it yours\n\n- A\n- B'), 'x', problems)
		assert.deepEqual(problems, [])
		assert.deepEqual(result?.intro, [{ type: 'p', content: [{ text: 'One ' }, { text: 'two', strong: true }, { text: ' ' }, { text: 'three', code: true }, { text: ' ' }, { text: 'docs', href: 'https://docs.avenvail.dev' }, { text: '.' }] }])
		assert.equal(result?.makeItYours[0]?.type, 'ul')
	})

	it('never passes HTML through', () => {
		const problems: Problem[] = []
		parsePage(page('<script>alert(1)</script>\n\nText <img src=x onerror=alert(1)>'), 'x', problems)
		assert.ok(problems.length >= 2)
		assert.ok(problems.every(p => p.blocking))
	})

	it('refuses links that are not https or site paths', () => {
		const problems: Problem[] = []
		parsePage(page('[x](javascript:alert(1))'), 'x', problems)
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

	it('publishes a page only with an introduction, two ways to make it yours and a verified example', () => {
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

describe('verified examples', () => {
	const slug = 'make-images-searchable'
	const withCopy = (change: (dir: string) => void) => {
		const dir = mkdtempSync(join(tmpdir(), 'library-'))
		try {
			cpSync(libraryRoot, dir, { recursive: true })
			change(join(dir, slug))
			return loadLibrary(dir, steps)
		}
		finally {
			rmSync(dir, { recursive: true, force: true })
		}
	}

	it('the published example matches its template and input', () => {
		const dir = join(libraryRoot, slug)
		const result = JSON.parse(readFileSync(join(dir, 'example', 'result.json'), 'utf8'))
		assert.equal(result.hashes.template, templateHash(JSON.parse(readFileSync(join(dir, 'template.json'), 'utf8'))))
		assert.equal(result.hashes.input, fileHash(join(dir, 'example', result.input.file)))
	})

	it('goes back to draft when the template changes what it does', () => {
		const { pages, problems } = withCopy((dir) => {
			const template = JSON.parse(readFileSync(join(dir, 'template.json'), 'utf8'))
			template.definition.steps[1].settings.preset = 'document'
			writeFileSync(join(dir, 'template.json'), JSON.stringify(template))
		})
		assert.equal(pages.find(p => p.slug === slug)?.published, false)
		assert.ok(problems.some(p => p.slug === slug && /capture it again/.test(p.message)))
	})

	it('stays published when only the wording changes', () => {
		const { pages } = withCopy((dir) => {
			const template = JSON.parse(readFileSync(join(dir, 'template.json'), 'utf8'))
			template.description = 'Other words.'
			template.keywords = ['other']
			writeFileSync(join(dir, 'template.json'), JSON.stringify(template, null, 2))
		})
		assert.equal(pages.find(p => p.slug === slug)?.published, true)
	})

	it('goes back to draft when the input file changes', () => {
		const { pages } = withCopy(dir => writeFileSync(join(dir, 'example', 'input.png'), 'other bytes'))
		assert.equal(pages.find(p => p.slug === slug)?.published, false)
	})

	it('hashes templates the same whatever the key order', () => {
		assert.equal(templateHash({ definition: { a: 1, b: [{ c: 2, d: 3 }] } }), templateHash({ definition: { b: [{ d: 3, c: 2 }], a: 1 } }))
	})
})

describe('outputProblem', () => {
	it('accepts what pages show', () => {
		assert.equal(outputProblem({ name: 'a.png', tags: ['x'], fields: [{ name: 'Total', value: '12' }], attachments: [{ name: 'OCR text', text: 'hi' }], messages: [{ to: 'ntfy', text: 'hi' }] }), null)
	})

	it('refuses empty, unknown and malformed output', () => {
		assert.match(outputProblem({})!, /empty/)
		assert.match(outputProblem({ summary: 'x' })!, /summary/)
		assert.match(outputProblem({ tags: [] })!, /tags/)
		assert.match(outputProblem({ fields: [{ name: 'Total' }] })!, /fields/)
		assert.match(outputProblem({ attachments: [{ name: 'a', text: 'b', extra: 'c' }] })!, /attachments/)
		assert.match(outputProblem(null)!, /output/)
	})
})

describe('relatedPages', () => {
	const base = loadLibrary(libraryRoot, steps).pages.find(p => p.slug === 'extract-receipt-details')!
	const make = (slug: string, extra: Partial<typeof base>) => ({ ...base, slug, title: slug, related: [], keywords: [], category: 'maintenance', ...extra })

	it('puts named pages first and leaves out the page itself', () => {
		const page = make('receipts', { related: ['b'], category: 'document-processing' })
		const pages = [page, make('a', { category: 'document-processing' }), make('b', {})]
		assert.deepEqual(relatedPages(page, pages), ['b', 'a'])
	})

	it('ranks the same use case above a shared connection, and leaves out pages that share only a connection', () => {
		const page = make('receipts', { category: 'document-processing', keywords: ['invoices'] })
		const pages = [
			page,
			make('screenshots', {}),
			make('invoices', { category: 'document-processing' }),
			make('scans', { keywords: ['invoices'], connections: [] }),
		]
		assert.deepEqual(relatedPages(page, pages), ['invoices', 'scans'])
	})
})

describe('requirementOf', () => {
	it('names what a connection must provide', () => {
		assert.equal(requirementOf('ai.chat', ['images']), 'Vision-capable AI connection')
		assert.equal(requirementOf('ai.chat', []), 'AI connection')
		assert.equal(requirementOf('ocr', []), 'OCR connection')
	})
})

describe('imageSize', () => {
	it('reads PNG, JPEG and WebP sizes', () => {
		const example = join(libraryRoot, 'make-images-searchable', 'example')
		assert.deepEqual(imageSize(readFileSync(join(example, 'input.png'))), { width: 800, height: 470 })
		assert.deepEqual(imageSize(readFileSync(join(example, 'search.webp'))), { width: 2128, height: 604 })
		assert.deepEqual(imageSize(readFileSync(join(libraryRoot, 'describe-and-tag-images', 'example', 'input.jpg'))), { width: 1280, height: 1091 })
		assert.equal(imageSize(Buffer.from('not an image')), null)
	})

	it('gives every example image its size', () => {
		const page = loadLibrary(libraryRoot, steps).pages.find(p => p.slug === 'make-images-searchable')!
		assert.deepEqual(page.example?.sizes['after.webp'], { width: 720, height: 764 })
	})
})
