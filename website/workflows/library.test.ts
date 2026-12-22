import assert from 'node:assert/strict'
import { cpSync, existsSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { describe, it } from 'node:test'
import { fileHash, imageSize, loadLibrary, outputProblem, parsePage, relatedPages, requirementOf, shotProblem, templateHash, captureArgs } from './library.ts'
import { featuredPages, featuredProblem, sortPages } from './order.ts'
import type { Problem } from './library.ts'

const libraryRoot = resolve(import.meta.dirname, '../../workflow-library')
const steps = JSON.parse(readFileSync(resolve(import.meta.dirname, '../../docs-site/data/steps.json'), 'utf8'))

/**
 * Copies the library to a temporary folder with every example's hashes made current, so tests of the publishing rules
 * don't depend on whether the repository's examples have been captured again yet.
 */
function freshLibrary() {
	const dir = mkdtempSync(join(tmpdir(), 'library-'))
	cpSync(libraryRoot, dir, { recursive: true })
	for (const slug of readdirSync(dir)) {
		const example = join(dir, slug, 'example')
		if (!existsSync(join(example, 'result.json'))) continue
		const result = JSON.parse(readFileSync(join(example, 'result.json'), 'utf8'))
		const shots = readdirSync(example).filter(f => /^(after|search)(-dark)?\.webp$/.test(f))
		result.hashes = {
			template: templateHash(JSON.parse(readFileSync(join(dir, slug, 'template.json'), 'utf8'))),
			input: fileHash(join(example, result.input.file)),
			screenshots: Object.fromEntries(shots.map(f => [f, fileHash(join(example, f))])),
		}
		writeFileSync(join(example, 'result.json'), JSON.stringify(result))
	}
	return dir
}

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

	it('allows featured positions 1 to 3 only', () => {
		const problems: Problem[] = []
		assert.equal(parsePage(page('Text', 'title: Test\nfeatured: 2'), 'x', problems)!.featured, 2)
		parsePage(page('Text', 'title: Test\nfeatured: 4'), 'x', problems)
		assert.deepEqual(problems.map(p => p.message), ['featured must be 1, 2 or 3: the Featured row holds three templates.'])
	})
})

describe('loadLibrary', () => {
	it('loads every template in the repository without blocking problems', () => {
		const { pages, problems } = loadLibrary(libraryRoot, steps)
		assert.deepEqual(problems.filter(p => p.blocking), [])
		assert.ok(pages.some(p => p.published), 'the production workflow index would be empty')
		for (const p of pages) assert.ok(p.overview.length > 0, `${p.slug} has no overview`)
	})

	it('publishes a page only with an introduction, two ways to make it yours and a verified example', () => {
		const dir = freshLibrary()
		try {
			const slug = 'make-images-searchable'
			const published = loadLibrary(dir, steps).pages.find(p => p.slug === slug)!
			assert.equal(published.published, !!published.example)
			assert.equal(published.example?.match, 'current')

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
		assert.deepEqual(summaries.workers, [])
		const videos = pages.find(p => p.slug === 'sort-videos-by-length')!
		assert.deepEqual(videos.workers.map(w => w.label), ['Avenvail Media worker'])
		const shrink = pages.find(p => p.slug === 'shrink-phone-videos')!
		assert.deepEqual(shrink.workers.map(w => w.label), ['Avenvail Media worker'], 'listed once for several media steps')
	})

	it('lists transcription once, as a connection or as the worker the template needs', () => {
		const { pages } = loadLibrary(libraryRoot, steps)
		const recordings = pages.find(p => p.slug === 'meeting-notes-from-recordings')!
		assert.deepEqual(recordings.connections.filter(c => c.integration === 'transcription').map(c => c.required), [false])
		assert.deepEqual(recordings.workers, [])
		assert.ok(recordings.integrations.includes('transcription'))
		const transcripts = pages.find(p => p.slug === 'meeting-notes-from-transcripts')!
		assert.deepEqual(transcripts.workers.map(w => w.label), ['Transcription'])
		assert.ok(transcripts.integrations.includes('transcription'))
	})
})

describe('verified examples', () => {
	const slug = 'make-images-searchable'
	const withCopy = (change: (dir: string) => void) => {
		const dir = freshLibrary()
		try {
			change(join(dir, slug))
			return loadLibrary(dir, steps)
		}
		finally {
			rmSync(dir, { recursive: true, force: true })
		}
	}

	it('labels reviewed v1 runs and accepts their canvases only for the schema-only migration', () => {
		const { pages } = loadLibrary(libraryRoot, steps)
		const reviewed = JSON.parse(readFileSync(join(import.meta.dirname, 'v1-captures.json'), 'utf8'))
		for (const page of pages) {
			const recorded = page.example?.hashes.template
			if (!recorded || reviewed[page.id] !== recorded) continue
			const template = JSON.parse(readFileSync(join(libraryRoot, page.slug, 'template.json'), 'utf8'))
			const original = { ...template, definition: { ...template.definition, schemaVersion: 1 } }
			if (template.definition.schemaVersion !== 2 || templateHash(original) !== recorded) continue
			assert.notEqual(recorded, templateHash(template))
			assert.equal(page.example?.match, 'v1', page.slug)
			assert.equal(page.published, true, page.slug)
			const shot = { width: 10, height: 10, template: recorded }
			const canvas = resolve(import.meta.dirname, '../public/workflows', page.slug)
			assert.equal(shotProblem(shot, template, canvas), null)
			for (const changed of [
				{ ...template, id: 'unreviewed' },
				{ ...template, definition: { ...template.definition, schemaVersion: 3 } },
				{ ...template, definition: { ...template.definition, options: { timeZone: 'UTC' } } },
				{ ...template, resources: [...(template.resources ?? []), { key: 'extra' }] },
				{ ...template, inputs: [...(template.inputs ?? []), { key: 'extra' }] },
			]) assert.match(shotProblem(shot, changed, canvas)!, /older version/)
		}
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

	it('goes back to draft when a screenshot isn\'t from the recorded run', () => {
		const record = (dir: string) => {
			const example = join(dir, 'example')
			const others = ['after-dark.webp', 'search.webp', 'search-dark.webp']
			for (const f of others) rmSync(join(example, f))
			const assets = JSON.parse(readFileSync(join(example, 'assets.json'), 'utf8'))
			for (const f of others) delete assets[f]
			writeFileSync(join(example, 'assets.json'), JSON.stringify(assets))
			const result = JSON.parse(readFileSync(join(example, 'result.json'), 'utf8'))
			delete result.search
			result.hashes.screenshots = { 'after.webp': fileHash(join(example, 'after.webp')) }
			writeFileSync(join(example, 'result.json'), JSON.stringify(result))
		}
		const recorded = withCopy(record)
		assert.equal(recorded.pages.find(p => p.slug === slug)?.published, true)
		const replaced = withCopy((dir) => {
			record(dir)
			writeFileSync(join(dir, 'example', 'after.webp'), 'other bytes')
		})
		assert.equal(replaced.pages.find(p => p.slug === slug)?.published, false)
		assert.ok(replaced.problems.some(p => p.slug === slug && /aren't the ones this run took/.test(p.message)))
	})

	it('goes back to draft without screenshot hashes', () => {
		const { pages } = withCopy((dir) => {
			const file = join(dir, 'example', 'result.json')
			const result = JSON.parse(readFileSync(file, 'utf8'))
			delete result.hashes.screenshots
			writeFileSync(file, JSON.stringify(result))
		})
		assert.equal(pages.find(p => p.slug === slug)?.published, false)
	})

	it('hashes templates the same whatever the key order', () => {
		assert.equal(templateHash({ definition: { a: 1, b: [{ c: 2, d: 3 }] } }), templateHash({ definition: { b: [{ d: 3, c: 2 }], a: 1 } }))
	})
})

describe('outputProblem', () => {
	it('accepts what pages show', () => {
		assert.equal(outputProblem({ name: 'a.png', tags: ['x'], fields: [{ name: 'Total', value: '12' }], attachments: [{ name: 'OCR text', text: 'hi' }], messages: [{ to: 'ntfy', text: 'hi' }] }), null)
		assert.equal(outputProblem({ size: { before: 2000, after: 900 }, sent: [{ to: 'Immich', where: 'Album' }], quarantined: { workflow: 'Optimize', error: 'Bad image' } }), null)
		assert.equal(outputProblem({ transcript: { language: 'en', text: 'Hello team.' }, files: [{ name: 'call.srt', text: '1\n00:00:00,000 --> 00:00:02,500\nHello team.' }] }), null)
	})

	it('refuses empty, unknown and malformed output', () => {
		assert.match(outputProblem({})!, /empty/)
		assert.match(outputProblem({ summary: 'x' })!, /summary/)
		assert.match(outputProblem({ tags: [] })!, /tags/)
		assert.match(outputProblem({ fields: [{ name: 'Total' }] })!, /fields/)
		assert.match(outputProblem({ attachments: [{ name: 'a', text: 'b', extra: 'c' }] })!, /attachments/)
		assert.match(outputProblem({ transcript: { language: 'en', text: '' } })!, /transcript/)
		assert.match(outputProblem({ files: [{ name: 'call.srt' }] })!, /files/)
		assert.equal(outputProblem({ files: [{ name: 'IMG_4021.mp4', folder: 'Playable videos', details: 'MP4, H.264, 1080 × 1920, 4 s, 248 KB' }] }), null)
		assert.match(outputProblem({ files: [{ name: 'IMG_4021.mp4', folder: 'Playable videos' }] })!, /files/)
		assert.match(outputProblem({ files: [{ name: 'IMG_4021.mp4', details: 'MP4', codec: 'h264' }] })!, /files/)
		assert.equal(outputProblem({ size: { before: 2000, after: 900 }, video: { before: 'MP4, H.264, 3840 × 2160, 4 s', after: 'MP4, H.265, 1920 × 1080, 4 s' } }), null)
		assert.match(outputProblem({ video: { before: 'MP4' } })!, /video/)
		assert.match(outputProblem(null)!, /output/)
		assert.match(outputProblem({ size: { before: 'big', after: 1 } })!, /size/)
		assert.match(outputProblem({ sent: [{ to: 'S3' }] })!, /sent/)
		assert.match(outputProblem({ quarantined: { workflow: 'Optimize' } })!, /quarantined/)
		assert.equal(outputProblem({ messages: [{ to: 'Discord', text: 'a.png', attachment: 'a.png' }] }), null)
		assert.match(outputProblem({ messages: [{ to: 'Discord', text: 'a.png', file: 'a.png' }] })!, /messages/)
		assert.equal(outputProblem({ messages: [{ to: 'ntfy', text: 'Share link', link: 'https://files.example.com/s/abc' }] }), null)
		assert.match(outputProblem({ messages: [{ to: 'ntfy', text: 'Share link', link: 'javascript:alert(1)' }] })!, /messages/)
	})
})

describe('sortPages', () => {
	const pages = [
		{ title: 'B', ai: 'required', featured: 0 },
		{ title: 'A', ai: 'required', featured: 0 },
		{ title: 'Z', ai: 'none', featured: 0 },
		{ title: 'X', ai: 'required', featured: 2 },
		{ title: 'Y', ai: 'required', featured: 1 },
	] as const

	it('puts pages without AI first, then sorts by title', () => {
		assert.deepEqual(sortPages([...pages]).map(p => p.title), ['Z', 'A', 'B', 'X', 'Y'])
	})

	it('lists featured pages in their order', () => {
		assert.deepEqual(featuredPages([...pages]).map(p => p.title), ['Y', 'X'])
	})

	it('refuses two pages in the same Featured position', () => {
		assert.equal(featuredProblem([{ slug: 'a', featured: 1 }, { slug: 'b', featured: 2 }, { slug: 'c', featured: 0 }, { slug: 'd', featured: 0 }]), null)
		assert.match(featuredProblem([{ slug: 'a', featured: 1 }, { slug: 'b', featured: 1 }])!, /a and b/)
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
		assert.deepEqual(imageSize(readFileSync(join(example, 'search.webp'))), { width: 2128, height: 640 })
		assert.deepEqual(imageSize(readFileSync(join(libraryRoot, 'describe-and-tag-images', 'example', 'input.jpg'))), { width: 1280, height: 1091 })
		assert.equal(imageSize(Buffer.from('not an image')), null)
	})

	it('gives every example image its size', () => {
		const page = loadLibrary(libraryRoot, steps).pages.find(p => p.slug === 'make-images-searchable')!
		assert.deepEqual(page.example?.sizes['after.webp'], { width: 720, height: 830 })
	})
})

describe('shotProblem', () => {
	const template = { definition: { steps: [{ id: 'a' }] }, resources: [], inputs: [] }
	const dir = mkdtempSync(join(tmpdir(), 'shots-'))
	writeFileSync(join(dir, 'canvas.webp'), '')
	const shot = { width: 10, height: 10, template: templateHash(template) }

	it('accepts screenshots of the current template', () => {
		assert.equal(shotProblem(shot, template, dir), null)
	})

	it('reports missing, stale and lost screenshots', () => {
		assert.match(shotProblem(undefined, template, dir)!, /No canvas screenshots/)
		assert.match(shotProblem(shot, { ...template, definition: { steps: [{ id: 'b' }] } }, dir)!, /older version/)
		assert.match(shotProblem({ ...shot, vertical: { width: 5, height: 20 } }, template, dir)!, /canvas-vertical\.webp is missing/)
		rmSync(dir, { recursive: true })
	})
})

describe('captureArgs', () => {
	it('reads back services, models, changed settings and notes', () => {
		const template = {
			resources: [{ key: 'ai', type: 'connection', name: 'AI connection' }, { key: 'folder', type: 'folder', name: 'Receipts' }],
			inputs: [
				{ key: 'length', name: 'Description length', type: 'choice', default: 'detailed', options: [{ value: 'short', label: 'Short' }, { value: 'detailed', label: 'Detailed' }] },
				{ key: 'max-tags', name: 'Most tags', type: 'number', default: 5 },
			],
		}
		const args = captureArgs(template, { configuration: [
			{ label: 'AI connection', value: 'OpenRouter' },
			{ label: 'Model', value: 'qwen/qwen4' },
			{ label: 'Decision model', value: 'baseten/bison-1' },
			{ label: 'Description length', value: 'Short' },
			{ label: 'Most tags', value: '5' },
			{ label: 'OCR engine', value: 'Tesseract 5.3.4, English' },
		] })
		assert.deepEqual(args, {
			services: { ai: 'OpenRouter' },
			models: { model: 'qwen/qwen4', decision: 'baseten/bison-1' },
			set: { length: 'short' },
			notes: { 'OCR engine': 'Tesseract 5.3.4, English' },
		})
	})
})
