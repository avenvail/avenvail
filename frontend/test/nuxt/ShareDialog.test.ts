import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SharingShareDialog } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const shareFile = vi.mocked(Api.shareFile) as unknown as Fn
const updateShare = vi.mocked(Api.updateShare) as unknown as Fn
const createShare = vi.mocked(Api.createShare) as unknown as Fn

afterEach(() => {
	document.body.innerHTML = ''
	vi.mocked(Api.shareFile).mockReset()
	vi.mocked(Api.updateShare).mockReset()
	vi.mocked(Api.createShare).mockReset()
})

function setInput(input: HTMLInputElement, value: string) {
	input.value = value
	input.dispatchEvent(new Event('input'))
}

describe('SharingShareDialog', () => {
	it('expires a new link at a chosen date and time and shows the time zone', async () => {
		shareFile.mockResolvedValue({ data: { id: 's1', url: 'https://example.test/s/x', expiresAt: null, hasPassword: false, maxDownloads: null } })
		const wrapper = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'cat.png' } as ShareTarget }, attachTo: document.body })

		document.body.querySelector('[data-testid="expiry-select"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
		await vi.waitFor(() => expect([...document.body.querySelectorAll('[role="option"]')].some(o => o.textContent?.includes('Custom date and time'))).toBe(true))
		const option = [...document.body.querySelectorAll<HTMLElement>('[role="option"]')].find(o => o.textContent?.includes('Custom date and time'))!
		const pickedAt = Date.now()
		option.dispatchEvent(new PointerEvent('pointerup', { bubbles: true }))
		option.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="expiry-at"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="expiry-zone"]')!.textContent).toContain('Time zone:')

		const at = document.body.querySelector<HTMLInputElement>('input[data-testid="expiry-at"]')!
		const weekFrom = (time: number) => localDateTimeInput(new Date(time + 7 * 24 * 3600_000).toISOString())
		expect([weekFrom(pickedAt), weekFrom(Date.now())]).toContain(at.value)
		setInput(at, '2000-01-01T09:00')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Pick a date and time in the future.'))
		expect(shareFile).not.toHaveBeenCalled()

		useState<Me | null>('me').value = { timeZone: 'America/Chicago' } as Me
		setInput(at, '2027-03-14T02:30')
		await vi.waitFor(() => expect(document.body.textContent).toContain('2027-03-14 02:30 does not exist in America/Chicago'))
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await new Promise(resolve => setTimeout(resolve, 20))
		expect(shareFile).not.toHaveBeenCalled()
		useState<Me | null>('me').value = null

		setInput(at, '2099-01-05T09:30')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(shareFile).toHaveBeenCalled())
		const body = (shareFile.mock.calls[0]![0] as { body: { expiresAt: string } }).body
		expect(body.expiresAt).toBe(instantFromLocalInput('2099-01-05T09:30'))
		wrapper.unmount()
	})

	it('sends an optional name with a new link and changes it in settings', async () => {
		shareFile.mockResolvedValue({ data: { id: 's1', url: 'https://example.test/s/x', expiresAt: null, hasPassword: false, maxDownloads: null, name: 'Client review' } })
		const wrapper = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'cat.png' } as ShareTarget }, attachTo: document.body })
		setInput(document.body.querySelector<HTMLInputElement>('input[data-testid="share-name"]')!, '  Client review ')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(shareFile).toHaveBeenCalled())
		expect((shareFile.mock.calls[0]![0] as { body: { name: string } }).body.name).toBe('Client review')
		wrapper.unmount()
		document.body.innerHTML = ''

		updateShare.mockResolvedValue({ data: {} })
		const share = { id: 's2', url: 'https://example.test/s/y', expiresAt: null, hasPassword: false, maxDownloads: null, name: 'Discord' } as Share
		const settings = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'cat.png' } as ShareTarget, share }, attachTo: document.body })
		const input = document.body.querySelector<HTMLInputElement>('input[data-testid="share-name"]')!
		expect(input.value).toBe('Discord')
		setInput(input, '')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(updateShare).toHaveBeenCalledWith({ path: { id: 's2' }, body: { name: '' } }))
		settings.unmount()
	})

	it('shares several files or a folder under one link', async () => {
		createShare.mockResolvedValue({ data: { id: 's1', url: 'https://example.test/s/x', expiresAt: null, hasPassword: false, maxDownloads: null, kind: 'files' } })
		const files = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'files', ids: ['a', 'b', 'c'] } as ShareTarget }, attachTo: document.body })
		expect(document.body.textContent).toContain('3 files')
		expect(document.body.textContent).toContain('download them one by one or all at once as a ZIP')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(createShare).toHaveBeenCalled())
		expect((createShare.mock.calls[0]![0] as { body: Record<string, unknown> }).body).toMatchObject({ fileIds: ['a', 'b', 'c'], expiresAt: null })
		expect(shareFile).not.toHaveBeenCalled()
		files.unmount()
		document.body.innerHTML = ''

		const folder = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'folder', id: 'd1', name: 'Invoices' } as ShareTarget }, attachTo: document.body })
		expect(document.body.textContent).toContain('Invoices')
		expect(document.body.textContent).toContain('Files you add to the folder later are shared too.')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(createShare).toHaveBeenCalledTimes(2))
		const body = (createShare.mock.calls[1]![0] as { body: Record<string, unknown> }).body
		expect(body.folderId).toBe('d1')
		expect(body.fileIds).toBeUndefined()
		folder.unmount()
	})
})
