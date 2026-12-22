import type { Mock } from 'vitest'
import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { file, withSetup } from './helpers'
import * as Api from '~/api/generated'

const toastAdd = vi.hoisted(() => vi.fn())
mockNuxtImport('useToast', () => () => ({ add: toastAdd }))

type Body = { body: { ids: string[] } }
const bulkFiles = vi.mocked(Api.bulkFiles) as unknown as Mock
const bulkTrash = vi.mocked(Api.bulkTrash) as unknown as Mock
const runWorkflow = vi.mocked(Api.runWorkflow) as unknown as Mock

const ids = Array.from({ length: 1201 }, (_, i) => `f${i}`)
const done = async ({ body }: Body) => ({ data: { items: body.ids.map(id => ({ id, ok: true, code: null })), succeeded: body.ids.length, failed: 0, trashed: true } })
const sizes = (mock: Mock) => mock.mock.calls.map(([o]) => (o as Body).body.ids.length)

beforeEach(() => {
	for (const mock of [toastAdd, bulkFiles, bulkTrash, runWorkflow]) mock.mockReset()
})

async function trashAll() {
	const selection = useFileSelection(() => ids)
	selection.selectAll()
	const afterBulk = vi.fn(async () => {})
	const { result, unmount } = await withSetup(() => useBulkActions({ selection, selectedFiles: ref(ids.map(id => file(id))), afterBulk }))
	await result.trash()
	return { selection, afterBulk, unmount }
}

describe('bulk actions on more files than one request takes', () => {
	it('trashes everything and undoes everything', async () => {
		bulkFiles.mockImplementation(done)
		bulkTrash.mockImplementation(done)
		const { selection, unmount } = await trashAll()

		expect(sizes(bulkFiles)).toEqual([500, 500, 201])
		expect(selection.size.value).toBe(0)
		expect(toastAdd).toHaveBeenCalledTimes(1)
		const toast = toastAdd.mock.calls[0]![0]
		expect(toast).toMatchObject({ title: 'Moved 1201 files to trash', color: 'success' })

		toast.actions[0].onClick()
		await vi.waitFor(() => expect(toastAdd).toHaveBeenCalledTimes(2))
		expect(sizes(bulkTrash)).toEqual([500, 500, 201])
		unmount()
	})

	it('reports what was done, and keeps the rest selected, when a later batch fails', async () => {
		bulkFiles.mockImplementationOnce(done).mockRejectedValueOnce(new Error('offline'))
		const { selection, afterBulk, unmount } = await trashAll()

		expect(bulkFiles).toHaveBeenCalledTimes(2)
		expect(selection.size.value).toBe(701)
		expect(toastAdd.mock.calls[0]![0]).toMatchObject({ title: 'Moved 500 files to trash', color: 'warning', description: expect.stringContaining('500 done, 701 left unchanged.') })
		expect(afterBulk).toHaveBeenCalled()
		unmount()
	})

	it('changes nothing when the first batch fails', async () => {
		bulkFiles.mockRejectedValueOnce(new Error('offline'))
		const { selection, unmount } = await trashAll()
		expect(bulkFiles).toHaveBeenCalledTimes(1)
		expect(selection.size.value).toBe(1201)
		expect(toastAdd.mock.calls[0]![0]).toMatchObject({ color: 'error' })
		unmount()
	})

	it('starts a workflow on 100 files at a time and adds up the result', async () => {
		runWorkflow.mockImplementation(async ({ body }: { body: { fileIds: string[] } }) => {
			const [skipped, ...started] = body.fileIds
			return { data: { runs: started.map(fileId => ({ fileId, runId: fileId })), skipped: [skipped] } }
		})
		const { result, unmount } = await withSetup(() => useSendToWorkflow(() => {}))
		await result.send({ id: 'w', name: 'Sort' } as WorkflowItem, ids.slice(0, 250))
		expect(runWorkflow).toHaveBeenCalledTimes(3)
		expect(toastAdd).toHaveBeenCalledTimes(1)
		expect(toastAdd.mock.calls[0]![0]).toMatchObject({ title: 'Started Sort on 247 files', description: '3 files were skipped' })
		unmount()
	})
})
