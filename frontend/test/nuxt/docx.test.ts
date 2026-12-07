// @vitest-environment jsdom
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import purify from 'dompurify'
import { describe, expect, it, vi } from 'vitest'
import { sanitizeDocumentHtml, wordToHtml } from '~/utils/docx'

vi.mock('mammoth', async () => ({ default: (await vi.importActual<{ default: unknown }>('mammoth/mammoth.browser.js')).default }))

const fixture = () => {
	const bytes = readFileSync(resolve('test/fixtures/lease.docx'))
	const data = new ArrayBuffer(bytes.byteLength)
	new Uint8Array(data).set(bytes)
	return data
}

describe('sanitizeDocumentHtml', () => {
	it('drops scripts, handlers, styles and unsafe links', () => {
		const html = sanitizeDocumentHtml(purify, [
			'<p style="color:red" class="x" onclick="alert(1)">Hi<script>alert(1)</script></p>',
			'<img src="x" onerror="alert(1)"><img src="data:image/png;base64,AAAA">',
			'<a href="javascript:alert(1)">bad</a><form><input></form><iframe src="https://example.com"></iframe><style>p{}</style>',
		].join(''))
		expect(html).not.toMatch(/script|onclick|onerror|style|class=|javascript:|<form|<input|<iframe/)
		expect(html).toContain('<p>Hi</p>')
		expect(html).toContain('src="data:image/png;base64,AAAA"')
	})

	it('opens outside links in a new tab and keeps links within the document', () => {
		const html = sanitizeDocumentHtml(purify, '<a href="https://example.com">out</a><a href="#note-1">note</a>')
		expect(html).toContain('<a href="https://example.com" target="_blank" rel="noopener noreferrer nofollow">out</a>')
		expect(html).toContain('<a href="#note-1">note</a>')
	})

	it('leaves the shared sanitizer without its hook afterwards', () => {
		sanitizeDocumentHtml(purify, '<p>x</p>')
		expect(purify.sanitize('<a href="https://example.com">out</a>')).not.toContain('target')
	})
})

describe('wordToHtml', () => {
	it('turns a .docx into headings, tables and safe links', async () => {
		const html = await wordToHtml(fixture())
		expect(html).toContain('<h1>Lease agreement</h1>')
		expect(html).toContain('<strong>first of the month</strong>')
		expect(html).toContain('<td><p>January</p></td>')
		expect(html).toContain('href="https://example.com/lease" target="_blank"')
		expect(html).toContain('&lt;script&gt;')
		expect(html).not.toContain('javascript:')
		expect(html).not.toContain('<script')
	})
})
