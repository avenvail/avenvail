import type { Mock } from 'vitest'
import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { deferred, file, withSetup } from './helpers'
import * as Api from '~/api/generated'

const { toastAdd, toastUpdate, toastRemove } = vi.hoisted(() => ({ toastAdd: vi.fn(), toastUpdate: vi.fn(), toastRemove: vi.fn() }))
mockNuxtImport('useToast', () => () => ({ add: toastAdd, update: toastUpdate, remove: toastRemove }))

type Body = { body: { ids: string[] } }
const bulkFiles = vi.mocked(Api.bulkFiles) as unknown as Mock
const bulkTrash = vi.mocked(Api.bulkTrash) as unknown as Mock
const runWorkflow = vi.mocked(Api.runWorkflow) as unknown as Mock

const ids = Array.from({ length: 1201 }, (_, i) => `f${i}`)
const done = async ({ body }: Body) => ({ data: { items: body.ids.map(id => ({ id, ok: true, code: null })), succeeded: body.ids.length, failed: 0, trashed: true } })
const toasts = () => toastAdd.mock.calls.map(([toast]) => toast).filter(toast => !String(toast.id).startsWith('bulk-progress'))
const sizes = (mock: Mock) => mock.mock.calls.map(([o]) => (o as Body).body.ids.length)

beforeEach(() => {
	for (const mock of [toastAdd, toastUpdate, toastRemove, bulkFiles, bulkTrash, runWorkflow]) mock.mockReset()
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
		expect(toasts()).toHaveLength(1)
		expect(toastUpdate.mock.calls.map(([, toast]) => toast.description)).toEqual(['500 of 1201 done. Keep this tab open.', '1000 of 1201 done. Keep this tab open.'])
		expect(toastRemove).toHaveBeenCalledWith(toastAdd.mock.calls[0]![0].id)
		const toast = toasts()[0]
		expect(toast).toMatchObject({ title: 'Moved 1201 files to trash', color: 'success' })

		toast.actions[0].onClick()
		await vi.waitFor(() => expect(toasts()).toHaveLength(2))
		expect(sizes(bulkTrash)).toEqual([500, 500, 201])
		unmount()
	})

	it('reports what was done, and keeps the rest selected, when a later batch fails', async () => {
		bulkFiles.mockImplementationOnce(done).mockRejectedValueOnce(new Error('offline'))
		bulkTrash.mockImplementation(done)
		const { selection, afterBulk, unmount } = await trashAll()

		expect(bulkFiles).toHaveBeenCalledTimes(2)
		expect(selection.size.value).toBe(701)
		expect(toasts()[0]).toMatchObject({ title: 'Moved 500 files to trash', color: 'warning', description: expect.stringContaining('500 done, 701 may not have changed.') })
		expect(afterBulk).toHaveBeenCalled()

		toasts()[0].actions[0].onClick()
		await vi.waitFor(() => expect(toasts()).toHaveLength(2))
		expect(bulkTrash.mock.calls.map(([o]) => (o as Body).body.ids)).toEqual([ids.slice(0, 500)])
		unmount()
	})

	it('changes nothing when the first batch fails', async () => {
		bulkFiles.mockRejectedValueOnce(new Error('offline'))
		const { selection, unmount } = await trashAll()
		expect(bulkFiles).toHaveBeenCalledTimes(1)
		expect(selection.size.value).toBe(1201)
		expect(toasts()[0]).toMatchObject({ color: 'error' })
		unmount()
	})

	it('starts a workflow on 100 files at a time and adds up the result', async () => {
		runWorkflow.mockImplementation(async ({ body }: { body: { fileIds: string[] } }) => {
			const [skipped, ...started] = body.fileIds
			return { data: { runs: started.map(fileId => ({ fileId, runId: fileId })), skipped: [skipped] } }
		})
		const { result, unmount } = await withSetup(() => useSendToWorkflow(() => {}))
		await result.send({ id: 'w', name: 'Sort' } as WorkflowItem, ids.slice(0, 250))
		expect(runWorkflow.mock.calls.map(([o]) => o.body.fileIds.length)).toEqual([100, 100, 50])
		expect(toasts()).toHaveLength(1)
		expect(toasts()[0]).toMatchObject({ title: 'Started Sort on 247 files', description: '3 files were skipped' })
		unmount()
	})

	it('says what started, was skipped and was left when a later workflow batch fails', async () => {
		runWorkflow
			.mockImplementationOnce(async ({ body }: { body: { fileIds: string[] } }) => ({ data: { runs: body.fileIds.slice(10).map(fileId => ({ fileId, runId: fileId })), skipped: body.fileIds.slice(0, 10) } }))
			.mockRejectedValueOnce(new Error('offline'))
		const { result, unmount } = await withSetup(() => useSendToWorkflow(() => {}))
		await result.send({ id: 'w', name: 'Sort' } as WorkflowItem, ids.slice(0, 250))
		expect(runWorkflow).toHaveBeenCalledTimes(2)
		expect(toasts()).toEqual([expect.objectContaining({ title: 'Started Sort on 90 files', color: 'warning', description: expect.stringContaining('10 skipped, 150 may not have started.') })])
		unmount()
	})

	it('gives each run its own progress toast, so one run never removes the next one\'s', async () => {
		bulkFiles.mockImplementation(done)
		const { result, unmount } = await withSetup(() => useBulkRun())
		const send = (batch: string[]) => Api.bulkFiles({ body: { action: 'move', ids: batch } })
		await result.sendAll(ids, send)
		await result.sendAll(ids, send)
		const [first, second] = toastAdd.mock.calls.map(([toast]) => toast.id)
		expect(first).not.toBe(second)
		expect(toastRemove.mock.calls).toEqual([[first], [second]])
		unmount()
	})

	it('sends nothing when there are no files', async () => {
		const { result, unmount } = await withSetup(() => useSendToWorkflow(() => {}))
		await result.send({ id: 'w', name: 'Sort' } as WorkflowItem, [])
		expect(runWorkflow).not.toHaveBeenCalled()
		const send = vi.fn()
		expect(await sendInBatches([], send)).toMatchObject({ items: [], succeeded: 0, failed: 0, unsent: 0 })
		expect(send).not.toHaveBeenCalled()
		expect(toastAdd).not.toHaveBeenCalled()
		unmount()
	})

	it('offers no undo when nothing was trashed', async () => {
		bulkFiles.mockImplementation(async ({ body }: Body) => ({ data: { items: body.ids.map(id => ({ id, ok: false, code: 'not_found' })), succeeded: 0, failed: body.ids.length, trashed: true } }))
		const { unmount } = await trashAll()
		expect(toasts()[0]).toMatchObject({ color: 'warning', actions: undefined })
		unmount()
	})

	it('counts failed and unsent files together when a later batch fails', async () => {
		const send = vi.fn()
			.mockImplementationOnce(async (batch: string[]) => ({ data: { items: batch.map((id, i) => ({ id, ok: i > 1, code: null })), succeeded: 498, failed: 2 } }))
			.mockRejectedValueOnce(new Error('offline'))
		const result = await sendInBatches(ids, send)
		expect(result).toMatchObject({ succeeded: 498, failed: 2, unsent: 701 })
		const { unmount } = await withSetup(() => bulkToast(useToast(), useI18n().t, result, 'Title', ''))
		expect(toasts()[0].description).toContain('498 done, 703 may not have changed.')
		unmount()
	})

	it('runs one change at a time, whichever part of the app starts it', async () => {
		const first = deferred<unknown>()
		bulkFiles.mockReturnValueOnce(first.promise)
		const { result: one, unmount } = await withSetup(() => useBulkRun())
		const { result: other, unmount: unmountOther } = await withSetup(() => useSendToWorkflow(() => {}))
		const running = one.sendAll(['a'], batch => Api.bulkFiles({ body: { action: 'move', ids: batch } }))
		expect(one.busy.value).toBe(true)
		await other.send({ id: 'w', name: 'Sort' } as WorkflowItem, ['a'])
		expect(runWorkflow).not.toHaveBeenCalled()
		expect(toasts()[0]).toMatchObject({ title: 'Another change is still running' })
		first.resolve(await done({ body: { ids: ['a'] } }))
		await running
		expect(one.busy.value).toBe(false)
		unmount()
		unmountOther()
	})
})
