import { flushPromises } from '@vue/test-utils'
import type { vi } from 'vitest'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, file, withSetup } from './helpers'

type Mock = ReturnType<typeof vi.fn<(options?: { query?: Record<string, unknown> }) => Promise<unknown>>>
const api = Api as unknown as Record<string, Mock>
const listFiles = api.listFiles!
const listShares = api.listShares!
const listWorkflows = api.listWorkflows!

function workflow(name: string, patch: Partial<WorkflowItem> = {}) {
	return { id: `w-${name}`, kind: 'library', name, enabled: true, ...patch }
}

function respond(name: string, data: unknown) {
	api[name]!.mockImplementation(async () => ({ data }))
}

function match(kind: SearchMatch['kind'], sourceName: string, parts: SearchMatch['parts'] = []): SearchMatch {
	return { kind, sourceId: 's', sourceName, parts, from: null, fromName: null, fromIcon: null }
}

const cleanups: (() => void)[] = []

beforeEach(() => {
	for (const name of ['listFiles', 'listShares', 'listWorkflows', 'listConnections', 'listConnectionTypes', 'listUploadLinks', 'listFolders', 'listTags', 'listFields']) api[name]!.mockReset()
	respond('listFiles', { items: [], total: 0 })
	respond('listShares', { items: [], nextCursor: null })
	respond('listWorkflows', { items: [workflow('Tag receipts'), workflow('Resize photos', { kind: 'intake' })] })
	respond('listConnections', { items: [{ id: 'c1', name: 'Home server', typeId: 'ollama' }, { id: 'c2', name: 'Receipts mail', typeId: 'smtp' }] })
	respond('listConnectionTypes', { items: [], capabilities: [] })
	respond('listUploadLinks', { items: [{ id: 'u1', title: 'Receipts from Sam', folderId: null, active: true }], nextCursor: null })
	respond('listFolders', { items: [{ id: 'f1', name: 'Receipts', parentId: null }] })
	respond('listTags', { items: [{ id: 't1', name: 'receipt', fileCount: 2 }] })
	respond('listFields', [{ id: 'fd1', key: 'vendor', label: 'Receipt vendor', type: 'text' }])
	clearNuxtState()
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

async function setup() {
	const term = ref('')
	const { result, unmount } = await withSetup(() => usePaletteSearch(term))
	cleanups.push(unmount)
	return { term, found: result }
}

describe('usePaletteSearch', () => {
	it('asks for nothing until there is a term', async () => {
		await setup()
		await flushPromises()
		expect(listFiles).not.toHaveBeenCalled()
		expect(listWorkflows).not.toHaveBeenCalled()
	})

	it('finds each kind of named item by name', async () => {
		respond('listShares', { items: [{ id: 's1', name: 'Receipts for Sam', active: true, url: 'https://x/s/1', file: { id: 'x', name: 'a.pdf' } }], nextCursor: null })
		listFiles.mockImplementation(async options => ({ data: options?.query?.only ? { items: [], total: 0 } : { items: [file('receipt-1')], total: 1 } }))
		const { term, found } = await setup()
		term.value = 'receipt'
		await flushPromises()
		expect(found.files.value.map(f => f.id)).toEqual(['receipt-1'])
		expect(found.shares.value.map(s => s.id)).toEqual(['s1'])
		expect(found.folders.value.map(f => f.id)).toEqual(['f1'])
		expect(found.tags.value.map(t => t.id)).toEqual(['t1'])
		expect(found.workflows.value.map(w => w.name)).toEqual(['Tag receipts'])
		expect(found.connections.value.map(c => c.id)).toEqual(['c2'])
		expect(found.uploadRequests.value.map(l => l.id)).toEqual(['u1'])
		expect(found.fields.value.map(f => f.id)).toEqual(['fd1'])
		expect(listShares).toHaveBeenCalledWith(expect.objectContaining({ query: { q: 'receipt', state: 'all', limit: 5 } }))
	})

	it('shows files without waiting for shared links', async () => {
		listShares.mockImplementation(() => new Promise(() => {}))
		respond('listFiles', { items: [file('a')], total: 1 })
		const { term, found } = await setup()
		term.value = 'a'
		await flushPromises()
		expect(found.files.value).toHaveLength(1)
		expect(found.loading.value).toBe(false)
	})

	it('keeps only the newest file results', async () => {
		const slow = deferred<unknown>()
		listFiles.mockImplementationOnce(() => slow.promise).mockImplementationOnce(async () => ({ data: { items: [file('new')], total: 1 } }))
		const { term, found } = await setup()
		term.value = 'ol'
		await flushPromises()
		term.value = 'new'
		await flushPromises()
		slow.resolve({ data: { items: [file('old')], total: 1 } })
		await flushPromises()
		expect(found.files.value.map(f => f.id)).toEqual(['new'])
	})

	it('fetches workflows again for each new search, not each keystroke', async () => {
		const { term, found } = await setup()
		term.value = 'r'
		await flushPromises()
		term.value = 're'
		await flushPromises()
		expect(listWorkflows).toHaveBeenCalledTimes(1)
		term.value = ''
		await flushPromises()
		expect(found.files.value).toEqual([])
		respond('listWorkflows', { items: [workflow('Rename uploads')] })
		term.value = 're'
		await flushPromises()
		expect(listWorkflows).toHaveBeenCalledTimes(2)
		expect(found.workflows.value.map(w => w.name)).toEqual(['Rename uploads'])
	})

	it('explains a search the server can\'t run', async () => {
		listFiles.mockImplementation(async () => { throw { data: { args: { problems: [{ code: 'nope', message: 'Unknown filter.' }] } } } })
		const { term, found } = await setup()
		term.value = 'zz:1'
		await flushPromises()
		expect(found.invalid.value).toBe('Unknown filter.')
		expect(found.files.value).toEqual([])
	})

	it('asks for files found only in their text apart, after three characters', async () => {
		const inText = (id: string) => file(id, undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'Document text', [{ text: 'the ', hit: false }, { text: 'invoice', hit: true }])] })
		listFiles.mockImplementation(async options => options?.query?.only === 'contents'
			? { data: { items: [inText('scan'), inText('deep')], total: 2 } }
			: { data: { items: [file('invoice-1'), inText('scan'), file('tagged', undefined, { matchedIn: ['tag'], matches: [match('tag', 'invoice')] })], total: 4 } })
		const { term, found } = await setup()
		term.value = 'invoice'
		await flushPromises()
		expect(found.files.value.map(f => f.id)).toEqual(['invoice-1', 'tagged'])
		expect(found.contents.value.map(f => f.id)).toEqual(['scan', 'deep'])
		expect(snippetText(snippetMatch(found.contents.value[0]!)!, m => m.sourceName!)).toBe('Document text: the invoice')
		expect(snippetMatch(found.contents.value[0]!)?.parts.filter(p => p.hit).map(p => p.text)).toEqual(['invoice'])
		expect(listFiles).toHaveBeenCalledWith(expect.objectContaining({ query: { q: 'invoice', sort: 'best', limit: 16 } }))
		expect(listFiles).toHaveBeenCalledWith(expect.objectContaining({ query: { q: 'invoice', sort: 'newest', only: 'contents', limit: 6 } }))
		listFiles.mockClear()
		term.value = 'in'
		await flushPromises()
		expect(found.contents.value).toEqual([])
		expect(listFiles).toHaveBeenCalledTimes(1)
	})

	it('keeps a file whose name has the word with the files', () => {
		const f = file('invoice', undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'Document text', [{ text: 'invoice', hit: true }])] })
		expect(foundInContents(f, 'invoice')).toBe(false)
	})

	it('cancels the previous request when the term changes', async () => {
		const signals: AbortSignal[] = []
		listFiles.mockImplementation((options) => {
			signals.push((options as { signal: AbortSignal }).signal)
			return new Promise(() => {})
		})
		const { term } = await setup()
		term.value = 'inv'
		await flushPromises()
		term.value = 'invo'
		await flushPromises()
		expect(signals.map(s => s.aborted)).toEqual([true, true, false, false])
	})

	it('keeps files found in their text with the files below three characters', async () => {
		const inText = file('scan', undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'in', hit: true }])] })
		respond('listFiles', { items: [inText], total: 1 })
		const { term, found } = await setup()
		term.value = 'in'
		await flushPromises()
		expect(found.files.value.map(f => f.id)).toEqual(['scan'])
		expect(found.contents.value).toEqual([])
	})

	it('checks the name against search words only, not filter values', () => {
		const f = file('image-01', undefined, { name: 'image-01.png', matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'invoice', hit: true }])] })
		expect(foundInContents(f, 'invoice type:image')).toBe(true)
		expect(foundInContents(f, 'image')).toBe(false)
	})

	it('shortens the text before the first matched word', () => {
		const f = file('scan', undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'NORTH STREET MARKET Saturday farmers market 1 Honey 500g 11.00 Sub', hit: false }, { text: 'total', hit: true }, { text: ' 25.50', hit: false }])] })
		expect(snippetMatch(f)?.parts).toEqual([{ text: '…farmers market 1 Honey 500g 11.00 Sub', hit: false }, { text: 'total', hit: true }, { text: ' 25.50', hit: false }])
	})

	it('keeps a file with the files when a tag matched beyond the snippets', () => {
		const f = file('scan', undefined, { matchedIn: ['attachment', 'tag'], matches: [match('attachment', 'OCR text', [{ text: 'invoice', hit: true }])] })
		expect(foundInContents(f, 'invoice')).toBe(false)
	})

	it('shows a tag or field match for files found by more than their name', () => {
		const f = file('readme', undefined, { matchedIn: ['tag'], matches: [match('name', '', [{ text: 'readme', hit: true }]), match('tag', 'tester', [{ text: 'tester', hit: true }])] })
		expect(snippetMatch(f)?.kind).toBe('tag')
		expect(snippetMatch(file('plain'))).toBeUndefined()
	})

	it('shows both file groups for the same query while the contents request is pending', async () => {
		const ocr = (id: string) => file(id, undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: id, hit: true }])] })
		const pending = deferred<unknown>()
		listFiles.mockImplementation(async options => ({ data: options?.query?.only ? { items: [ocr('scan-a')], total: 1 } : { items: [], total: 1 } }))
		const { term, found } = await setup()
		term.value = 'invoice'
		await flushPromises()
		expect(found.contents.value.map(f => f.id)).toEqual(['scan-a'])
		listFiles.mockImplementation(options => options?.query?.only ? pending.promise : Promise.resolve({ data: { items: [file('payroll'), ocr('scan-b')], total: 2 } }))
		term.value = 'payroll'
		await flushPromises()
		expect(found.searched.value).toBe('payroll')
		expect(found.files.value.map(f => f.id)).toEqual(['payroll'])
		expect(found.contents.value.map(f => f.id)).toEqual(['scan-b'])
	})

	it('falls back to the regular page when the contents request fails', async () => {
		const scan = file('scan', undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'invoice', hit: true }])] })
		listFiles.mockImplementation(async (options) => {
			if (options?.query?.only) throw new Error('offline')
			return { data: { items: [scan], total: 1 } }
		})
		const { term, found } = await setup()
		term.value = 'invoice'
		await flushPromises()
		expect(found.contents.value.map(f => f.id)).toEqual(['scan'])
		expect(found.total.value).toBe(1)
	})

	it('forgets the previous count when the regular request fails', async () => {
		respond('listFiles', { items: [file('invoice')], total: 73 })
		const { term, found } = await setup()
		term.value = 'invoice'
		await flushPromises()
		expect(found.total.value).toBe(73)
		listFiles.mockImplementation(async (options) => {
			if (!options?.query?.only) throw new Error('offline')
			return { data: { items: [file('scan', undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'payroll', hit: true }])] })], total: 1 } }
		})
		term.value = 'payroll'
		await flushPromises()
		expect(found.contents.value.map(f => f.id)).toEqual(['scan'])
		expect(found.total.value).toBeNull()
	})

	it('looks for files by their text only when the search words are long enough', async () => {
		const { term } = await setup()
		for (const q of ['type:image', '-draft', 'a type:image']) {
			listFiles.mockClear()
			term.value = q
			await flushPromises()
			expect(listFiles).toHaveBeenCalledTimes(1)
		}
		expect(searchesContents('inv type:image')).toBe(true)
	})

	it('checks a quoted phrase against the name as a whole', () => {
		const f = file('n', undefined, { name: 'north-2026.pdf', matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'north street', hit: true }])] })
		expect(foundInContents(f, '"north street"')).toBe(true)
		expect(foundInContents(f, 'north street')).toBe(false)
	})

	it('doesn\'t reuse the contents of an earlier search for the same words', async () => {
		const ocr = (id: string) => file(id, undefined, { matchedIn: ['attachment'], matches: [match('attachment', 'OCR text', [{ text: 'x', hit: true }])] })
		listFiles.mockImplementation(async options => ({ data: options?.query?.only ? { items: [ocr('old')], total: 1 } : { items: [], total: 0 } }))
		const { term, found } = await setup()
		term.value = 'invoice'
		await flushPromises()
		expect(found.contents.value.map(f => f.id)).toEqual(['old'])
		term.value = 'in'
		await flushPromises()
		const pending = deferred<unknown>()
		listFiles.mockImplementation(options => options?.query?.only ? pending.promise : Promise.resolve({ data: { items: [ocr('fresh')], total: 1 } }))
		term.value = 'invoice'
		await flushPromises()
		expect(found.contents.value.map(f => f.id)).toEqual(['fresh'])
	})

	it('keeps the words before the match when a long token ends right before it', () => {
		const f = file('u', undefined, { matches: [match('attachment', 'OCR text', [{ text: 'see https://example.com/a/very/long/path/to/some/file.pdf ', hit: false }, { text: 'invoice', hit: true }])] })
		expect(snippetMatch(f)?.parts[0]?.text).toBe('…e.com/a/very/long/path/to/some/file.pdf ')
	})
})
