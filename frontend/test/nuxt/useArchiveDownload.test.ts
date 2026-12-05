import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { withSetup } from './helpers'
import * as Api from '~/api/generated'

const notifyError = vi.hoisted(() => vi.fn())
mockNuxtImport('useErrorToast', () => () => notifyError)

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const createArchive = vi.mocked(Api.createArchive) as unknown as Mock

const clicked: string[] = []
const click = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
	clicked.push(this.getAttribute('href')!)
})

afterEach(() => {
	clicked.length = 0
	createArchive.mockReset()
	notifyError.mockReset()
	click.mockClear()
})

describe('useArchiveDownload', () => {
	it('downloads one file as it is, without a ZIP', async () => {
		const { result, unmount } = await withSetup(() => useArchiveDownload())
		await result.download({ fileIds: ['f1'] })
		expect(createArchive).not.toHaveBeenCalled()
		expect(clicked).toEqual(['/api/v1/files/f1/content?download=1'])
		expect(document.body.querySelector('a[download]')).toBeNull()
		unmount()
	})

	it('prepares a ZIP of several files and folders and opens its address', async () => {
		let resolve!: (value: unknown) => void
		createArchive.mockReturnValue(new Promise((r) => { resolve = r }))
		const { result, unmount } = await withSetup(() => useArchiveDownload())
		const pending = result.download({ fileIds: ['f1', 'f2'], folderIds: ['d1'] })
		expect(result.busy.value).toBe(true)
		resolve({ data: { url: 'https://example.test/api/v1/files/archive/abc', fileCount: 3, size: 10, expiresAt: '2026-12-05T00:00:00Z' } })
		await pending
		expect(createArchive).toHaveBeenCalledWith({ body: { fileIds: ['f1', 'f2'], folderIds: ['d1'] } })
		expect(clicked).toEqual(['https://example.test/api/v1/files/archive/abc'])
		expect(result.busy.value).toBe(false)
		unmount()
	})

	it('says why a ZIP could not be prepared', async () => {
		const problem = { data: { title: 'Too many files' } }
		createArchive.mockRejectedValue(problem)
		const { result, unmount } = await withSetup(() => useArchiveDownload())
		await result.download({ folderIds: ['d1'] })
		expect(notifyError).toHaveBeenCalledWith('Could not start the download', problem)
		expect(clicked).toEqual([])
		unmount()
	})
})
