import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

type Change = { fileIds?: string[] }
const live = vi.hoisted(() => ({
	handlers: new Map<string, ((change: Change) => void)[]>(),
	resync: [] as (() => void)[],
	connected: { value: true },
}))

mockNuxtImport('useLiveEvents', () => () => ({
	connected: computed(() => live.connected.value),
	on: (event: string, handler: (change: Change) => void) => {
		live.handlers.set(event, [...live.handlers.get(event) ?? [], handler])
		return () => {}
	},
	onResync: (handler: () => void) => {
		live.resync.push(handler)
		return () => {}
	},
}))

type GetCall = { path: { id: string } }
const getFile = vi.mocked(Api.getFile) as unknown as ReturnType<typeof vi.fn<(options: GetCall) => Promise<unknown>>>
const getAutomation = vi.mocked(Api.getFilesAutomation) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>

function detail(id: string, patch: Partial<FileDetail> = {}): { data: FileDetail } {
	return {
		data: {
			id,
			name: `${id}.png`,
			mimeType: 'image/png',
			size: 1,
			revision: 1,
			contentUrl: `/f/${id}`,
			processing: [],
			runs: [],
			shares: [],
			tags: [],
			...patch,
		} as unknown as FileDetail,
	}
}

function emit(event: string, fileIds: string[]) {
	for (const handler of live.handlers.get(event) ?? []) handler({ fileIds })
}

const cleanups: (() => void)[] = []

async function setup(initial = 'a') {
	const state = reactive({ id: initial, paused: false, automation: null as FileAutomationStatus | null })
	const onChanged = vi.fn()
	const { result, unmount } = await withSetup(() => useFileDetail({
		id: () => state.id,
		automation: () => state.automation,
		paused: () => state.paused,
		onChanged,
	}))
	cleanups.push(unmount)
	await vi.waitFor(() => expect(result.file.value ?? result.loadError.value).toBeTruthy())
	return { detail: result, state, onChanged }
}

beforeEach(() => {
	live.handlers.clear()
	live.resync.length = 0
	live.connected.value = true
	getFile.mockReset()
	getAutomation.mockReset()
})

afterEach(() => {
	vi.useRealTimers()
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useFileDetail', () => {
	it('loads the file for the id, and again when the id changes', async () => {
		getFile.mockImplementation(async ({ path }) => detail(path.id))
		const { detail: d, state } = await setup()
		expect(d.file.value?.id).toBe('a')

		state.id = 'b'
		await vi.waitFor(() => expect(d.file.value?.id).toBe('b'))
	})

	it('shows the error when the file fails to load', async () => {
		getFile.mockRejectedValue({ data: { title: 'Not found' } })
		const { detail: d } = await setup()
		expect(d.file.value).toBeNull()
		expect(d.loadError.value).toBe(problemMessage({ data: { title: 'Not found' } }))
	})

	it('keeps the newer file when an older load answers last', async () => {
		const older = deferred<unknown>()
		getFile.mockResolvedValueOnce(detail('a'))
		const { detail: d, state } = await setup()

		getFile.mockReturnValueOnce(older.promise).mockResolvedValueOnce(detail('c'))
		state.id = 'b'
		await nextTick()
		state.id = 'c'
		await vi.waitFor(() => expect(d.file.value?.id).toBe('c'))
		older.resolve(detail('b'))
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(d.file.value?.id).toBe('c')
	})

	it('reloads on a live change to this file only', async () => {
		getFile.mockResolvedValueOnce(detail('a')).mockResolvedValueOnce(detail('a', { name: 'renamed.png', revision: 2 }))
		const { detail: d, onChanged } = await setup()

		emit('files.changed', ['other'])
		expect(getFile).toHaveBeenCalledTimes(1)

		emit('runs.changed', ['a'])
		await vi.waitFor(() => expect(d.file.value?.name).toBe('renamed.png'))
		expect(onChanged).not.toHaveBeenCalled()
	})

	it('holds live changes while paused and applies them once it resumes', async () => {
		getFile.mockResolvedValueOnce(detail('a')).mockResolvedValueOnce(detail('a', { name: 'renamed.png' }))
		const { detail: d, state } = await setup()

		state.paused = true
		await nextTick()
		emit('files.changed', ['a'])
		live.resync.forEach(handler => handler())
		expect(getFile).toHaveBeenCalledTimes(1)

		state.paused = false
		await vi.waitFor(() => expect(d.file.value?.name).toBe('renamed.png'))
		expect(getFile).toHaveBeenCalledTimes(2)
	})

	it('previews a document by the text read from it, once that text is there', async () => {
		const fetch = vi.fn(async (url: string) => new Response(url === '/t/1' ? 'Lease agreement' : 'Second reading'))
		vi.stubGlobal('fetch', fetch)
		const docx = { name: 'lease.docx', mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }
		const attachment = (n: number) => ({ id: `t${n}`, name: 'Document text', contentUrl: `/t/${n}` })
		getFile
			.mockResolvedValueOnce(detail('a', { ...docx, attachments: [] } as Partial<FileDetail>))
			.mockResolvedValueOnce(detail('a', { ...docx, attachments: [attachment(1)] } as Partial<FileDetail>))
			.mockResolvedValueOnce(detail('a', { ...docx, attachments: [attachment(2)] } as Partial<FileDetail>))
		const { detail: d } = await setup()
		expect(d.textPreview.value).toBeNull()

		emit('files.changed', ['a'])
		await vi.waitFor(() => expect(d.textPreview.value).toBe('Lease agreement'))

		emit('files.changed', ['a'])
		await vi.waitFor(() => expect(d.textPreview.value).toBe('Second reading'))
		expect(fetch.mock.calls.map(c => c[0])).toEqual(['/t/1', '/t/2'])
		vi.unstubAllGlobals()
	})

	it('keeps the newest document text when an older request answers last, or none once it is gone', async () => {
		let releaseOld!: () => void
		const old = new Promise<void>((resolve) => { releaseOld = resolve })
		vi.stubGlobal('fetch', vi.fn(async (url: string) => {
			if (url === '/race/1') await old
			return new Response(url === '/race/1' ? 'Old text' : 'New text')
		}))
		const docx = { name: 'lease.docx', mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document' }
		const withText = (n: number | null) => detail('a', { ...docx, attachments: n ? [{ id: `t${n}`, name: 'Document text', contentUrl: `/race/${n}` }] : [] } as Partial<FileDetail>)
		getFile.mockResolvedValueOnce(withText(1)).mockResolvedValueOnce(withText(2)).mockResolvedValueOnce(withText(null))
		const { detail: d } = await setup()

		emit('files.changed', ['a'])
		await vi.waitFor(() => expect(d.textPreview.value).toBe('New text'))
		releaseOld()
		await new Promise(resolve => setTimeout(resolve, 0))
		expect(d.textPreview.value).toBe('New text')

		emit('files.changed', ['a'])
		await vi.waitFor(() => expect(d.textPreview.value).toBeNull())
		vi.unstubAllGlobals()
	})

	it('shows that the file was removed elsewhere', async () => {
		getFile.mockResolvedValueOnce(detail('a'))
		const { detail: d } = await setup()

		emit('files.removed', ['a'])

		expect(d.file.value).toBeNull()
		expect(d.loadError.value).toBeTruthy()
	})

	it('reloads quietly when the list reports a different automation status', async () => {
		getFile.mockResolvedValueOnce(detail('a')).mockResolvedValueOnce(detail('a', { runs: [{ runId: 'r1', state: 'running', createdAt: '' }] as FileRunItem[] }))
		const { detail: d, state, onChanged } = await setup()

		state.automation = { state: 'running', running: 1, runId: null, processing: null, startsWhenProcessed: false }
		await vi.waitFor(() => expect(d.runs.value).toHaveLength(1))
		expect(onChanged).not.toHaveBeenCalled()
	})

	it('polls a pending preview while the stream is down and reports it once ready', async () => {
		live.connected.value = false
		vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
		getFile.mockResolvedValueOnce(detail('a', { processing: [{ state: 'queued' }] as FileDetail['processing'] }))
		const { detail: d, onChanged } = await setup()
		expect(d.previewPending.value).toBe(true)

		getFile.mockResolvedValueOnce(detail('a', { processing: [{ state: 'succeeded' }] as FileDetail['processing'] }))
		await vi.advanceTimersByTimeAsync(5000)

		expect(d.previewPending.value).toBe(false)
		expect(onChanged).toHaveBeenCalledWith(expect.objectContaining({ id: 'a' }))
	})

	it('tells reading a document\'s text apart from making a preview', async () => {
		getFile.mockResolvedValueOnce(detail('a', { processing: [
			{ processor: 'avenvail.documents.text', state: 'queued' },
			{ processor: 'avenvail.images.thumbnails', state: 'failed', error: 'bad image' },
		] as FileDetail['processing'] }))
		const { detail: d } = await setup()
		expect(d.pendingKind.value).toBe('text')
		expect(d.failedKind.value).toBe('preview')

		getFile.mockResolvedValueOnce(detail('b', { processing: [
			{ processor: 'avenvail.documents.text', state: 'failed', error: 'The PDF is protected with a password.' },
			{ processor: 'avenvail.images.thumbnails', state: 'queued' },
		] as FileDetail['processing'] }))
		await d.load()
		expect(d.failedKind.value).toBe('text')
		expect(d.pendingKind.value).toBe('preview')
	})

	it('polls running workflows while the stream is down and reports a finished one', async () => {
		live.connected.value = false
		vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
		getFile.mockResolvedValueOnce(detail('a', { runs: [{ runId: 'r1', state: 'running', createdAt: '' }] as FileRunItem[] }))
		const { detail: d, onChanged } = await setup()

		getAutomation.mockResolvedValueOnce({ data: { items: [{ fileId: 'a', status: null }] } })
		getFile.mockResolvedValueOnce(detail('a', { runs: [{ runId: 'r1', state: 'succeeded', createdAt: '' }] as FileRunItem[] }))
		await vi.advanceTimersByTimeAsync(2000)

		expect(getAutomation).toHaveBeenCalledTimes(1)
		expect(d.runs.value[0]?.state).toBe('succeeded')
		expect(onChanged).toHaveBeenCalledTimes(1)
	})

	it('doesn\'t reload a running workflow\'s file while processing is at work on it too', async () => {
		live.connected.value = false
		vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
		getFile.mockResolvedValueOnce(detail('a', { runs: [{ runId: 'r1', state: 'running', createdAt: '' }] as FileRunItem[] }))
		const { onChanged } = await setup()

		getAutomation.mockResolvedValue({ data: { items: [{ fileId: 'a', status: { state: 'running', running: 1, runId: null, processing: ['Transcript'], startsWhenProcessed: true } }] } })
		await vi.advanceTimersByTimeAsync(2000 + 3000 + 4500)

		expect(getAutomation).toHaveBeenCalledTimes(3)
		expect(getFile).toHaveBeenCalledTimes(1)
		expect(onChanged).not.toHaveBeenCalled()
	})

	it('leaves transcription out of the preview\'s progress and failures', async () => {
		getFile.mockResolvedValue(detail('a', { processing: [
			{ processor: 'avenvail.transcription.transcribe', state: 'queued' },
			{ processor: 'avenvail.transcription.transcribe', state: 'failed', error: 'The audio is damaged.' },
		] as FileDetail['processing'] }))
		const { detail: d } = await setup()

		expect(d.previewPending.value).toBe(false)
		expect(d.previewFailed.value).toBeNull()
	})

	it('ignores an error from a load that a newer load replaced', async () => {
		const older = deferred<unknown>()
		getFile.mockResolvedValueOnce(detail('a'))
		const { detail: d, state } = await setup()

		getFile.mockReturnValueOnce(older.promise).mockResolvedValueOnce(detail('c'))
		state.id = 'b'
		await nextTick()
		state.id = 'c'
		await vi.waitFor(() => expect(d.file.value?.id).toBe('c'))
		older.reject(new Error('offline'))
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(d.file.value?.id).toBe('c')
		expect(d.loadError.value).toBeNull()
	})
})
