// @vitest-environment jsdom
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import purify from 'dompurify'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { maxWordUnpackedBytes, sanitizeDocumentHtml, unpackedSize, wordConvertTimeoutMs, wordToHtml } from '~/utils/docx'
import { docxToHtml } from '~/workers/docxConvert'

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

/** Lets a test answer, or not, as the docx worker would. */
class FakeWorker {
	static last: FakeWorker | undefined
	static reply: ((data: ArrayBuffer) => unknown) | null = null
	onmessage: ((e: MessageEvent) => void) | null = null
	onerror: ((e: ErrorEvent) => void) | null = null
	terminated = false
	constructor() { FakeWorker.last = this }
	postMessage(data: ArrayBuffer) {
		const reply = FakeWorker.reply
		if (reply) queueMicrotask(() => this.onmessage?.({ data: reply(data) } as MessageEvent))
	}

	terminate() { this.terminated = true }
}

afterEach(() => {
	vi.unstubAllGlobals()
	vi.useRealTimers()
	FakeWorker.last = undefined
	FakeWorker.reply = null
})

function withDeclaredSize(data: ArrayBuffer, size: number) {
	const copy = data.slice(0)
	const view = new DataView(copy)
	for (let i = 0; i < copy.byteLength - 4; i++) {
		if (view.getUint32(i, true) === 0x02014B50) {
			view.setUint32(i + 24, size, true)
			break
		}
	}
	return copy
}

describe('docxToHtml', () => {
	it('turns a .docx into headings, tables and links', async () => {
		const html = sanitizeDocumentHtml(purify, await docxToHtml(fixture()))
		expect(html).toContain('<h1>Lease agreement</h1>')
		expect(html).toContain('<strong>first of the month</strong>')
		expect(html).toContain('<td><p>January</p></td>')
		expect(html).toContain('href="https://example.com/lease" target="_blank"')
		expect(html).toContain('&lt;script&gt;')
		expect(html).not.toContain('javascript:')
		expect(html).not.toContain('<script')
	})
})

describe('unpackedSize', () => {
	it('adds up what a zip says its entries unpack to', () => {
		const size = unpackedSize(fixture())!
		expect(size).toBeGreaterThan(fixture().byteLength)
		expect(size).toBeLessThan(10_000)
	})

	it('gives up on anything that is not a readable zip', () => {
		expect(unpackedSize(new TextEncoder().encode('not a zip at all, just some text').buffer as ArrayBuffer)).toBeNull()
		expect(unpackedSize(fixture().slice(0, 200))).toBeNull()
		expect(unpackedSize(withDeclaredSize(fixture(), 0xFFFFFFFF))).toBeNull()
	})
})

describe('wordToHtml', () => {
	it('converts in a worker and sanitizes what comes back', async () => {
		vi.stubGlobal('Worker', FakeWorker)
		FakeWorker.reply = () => ({ html: '<p onclick="x">Hi</p><script>alert(1)</script>' })
		expect(await wordToHtml(fixture())).toBe('<p>Hi</p>')
		expect(FakeWorker.last?.terminated).toBe(true)
	})

	it('refuses documents that unpack too large without starting a worker', async () => {
		vi.stubGlobal('Worker', FakeWorker)
		await expect(wordToHtml(withDeclaredSize(fixture(), maxWordUnpackedBytes + 1))).rejects.toThrow('too large')
		expect(FakeWorker.last).toBeUndefined()
	})

	it('never starts a worker for a conversion that was already cancelled', async () => {
		vi.stubGlobal('Worker', FakeWorker)
		const aborter = new AbortController()
		aborter.abort()
		await expect(wordToHtml(fixture(), aborter.signal)).rejects.toThrow('aborted')
		expect(FakeWorker.last).toBeUndefined()
	})

	it('stops the worker when the converter fails, takes too long or is no longer wanted', async () => {
		vi.stubGlobal('Worker', FakeWorker)
		FakeWorker.reply = () => ({ error: 'corrupt' })
		await expect(wordToHtml(fixture())).rejects.toThrow('corrupt')
		expect(FakeWorker.last?.terminated).toBe(true)

		FakeWorker.reply = null
		vi.useFakeTimers()
		const slow = wordToHtml(fixture())
		const slowResult = expect(slow).rejects.toThrow('timed out')
		await vi.advanceTimersByTimeAsync(wordConvertTimeoutMs)
		await slowResult
		expect(FakeWorker.last?.terminated).toBe(true)

		const aborter = new AbortController()
		const abandoned = wordToHtml(fixture(), aborter.signal)
		const abandonedResult = expect(abandoned).rejects.toThrow('aborted')
		await vi.advanceTimersByTimeAsync(0)
		aborter.abort()
		await abandonedResult
		expect(FakeWorker.last?.terminated).toBe(true)
	})
})
