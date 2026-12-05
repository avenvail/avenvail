import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SharingShareDialog } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const shareFile = vi.mocked(Api.shareFile) as unknown as Fn

afterEach(() => {
	document.body.innerHTML = ''
	vi.mocked(Api.shareFile).mockReset()
})

function setInput(input: HTMLInputElement, value: string) {
	input.value = value
	input.dispatchEvent(new Event('input'))
}

describe('SharingShareDialog', () => {
	it('expires a new link at a chosen date and time and shows the time zone', async () => {
		shareFile.mockResolvedValue({ data: { id: 's1', url: 'https://example.test/s/x', expiresAt: null, hasPassword: false, maxDownloads: null } })
		const wrapper = await mountSuspended(SharingShareDialog, { props: { open: true, file: { id: 'f1', name: 'cat.png' } }, attachTo: document.body })

		document.body.querySelector('[data-testid="expiry-select"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
		await vi.waitFor(() => expect([...document.body.querySelectorAll('[role="option"]')].some(o => o.textContent?.includes('Custom date and time'))).toBe(true))
		const option = [...document.body.querySelectorAll<HTMLElement>('[role="option"]')].find(o => o.textContent?.includes('Custom date and time'))!
		option.dispatchEvent(new PointerEvent('pointerup', { bubbles: true }))
		option.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="expiry-at"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="expiry-zone"]')!.textContent).toContain('Time zone:')

		const at = document.body.querySelector<HTMLInputElement>('input[data-testid="expiry-at"]')!
		expect(at.value).toBe(localDateTimeInput(new Date(Date.now() + 7 * 24 * 3600_000).toISOString()))
		setInput(at, '2000-01-01T09:00')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Pick a date and time in the future.'))
		expect(shareFile).not.toHaveBeenCalled()

		setInput(at, '2099-01-05T09:30')
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(shareFile).toHaveBeenCalled())
		const body = (shareFile.mock.calls[0]![0] as { body: { expiresAt: string } }).body
		expect(body.expiresAt).toBe(instantFromLocalInput('2099-01-05T09:30'))
		wrapper.unmount()
	})
})
