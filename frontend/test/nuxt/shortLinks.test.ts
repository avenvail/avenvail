import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SharingShortLinkDialog } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const createShortLink = vi.mocked(Api.createShortLink) as unknown as Fn

afterEach(() => {
	document.body.innerHTML = ''
	vi.mocked(Api.createShortLink).mockReset()
})

describe('short link form', () => {
	const now = Date.parse('2026-12-06T12:00:00Z')

	it('accepts web addresses and adds https to bare ones', () => {
		expect(shortLinkFormError({ ...shortLinkForm('example.com/page') }, now)).toBeNull()
		expect(shortLinkBody(shortLinkForm('example.com/page'), now).url).toBe('https://example.com/page')
		expect(shortLinkBody(shortLinkForm(' http://example.com '), now).url).toBe('http://example.com')
	})

	it('refuses addresses the server would refuse', () => {
		for (const url of ['', 'javascript:alert(1)', 'ftp://example.com', 'https://user:pw@example.com', 'https://']) {
			expect(shortLinkFormError(shortLinkForm(url), now), url).toBe('urlInvalid')
		}
	})

	it('checks custom endings', () => {
		const form = (code: string) => ({ ...shortLinkForm('https://example.com'), code })
		expect(shortLinkFormError(form('release-notes_1'), now)).toBeNull()
		expect(shortLinkFormError(form('ab'), now)).toBe('codeInvalid')
		expect(shortLinkFormError(form('-x-y'), now)).toBe('codeInvalid')
		expect(shortLinkFormError(form('a/b/c'), now)).toBe('codeInvalid')
		expect(shortLinkBody(form('  '), now).code).toBeNull()
	})

	it('never expires by default and turns a preset into an instant', () => {
		expect(shortLinkBody(shortLinkForm('https://example.com'), now).expiresAt).toBeNull()
		expect(shortLinkBody({ ...shortLinkForm('https://example.com'), expiryHours: 24 }, now).expiresAt).toBe('2026-12-07T12:00:00.000Z')
	})

	it('names the state of a link', () => {
		expect(shortLinkState({ active: true, revokedAt: null })).toBe('active')
		expect(shortLinkState({ active: false, revokedAt: null })).toBe('expired')
		expect(shortLinkState({ active: false, revokedAt: '2026-12-06T00:00:00Z' })).toBe('revoked')
	})
})

describe('SharingShortLinkDialog', () => {
	it('creates the link and shows it to copy', async () => {
		const link = { id: 'l1', code: 'docs', url: 'https://files.example.test/l/docs', target: 'https://example.com/', active: true, clicks: 0, createdAt: '2026-12-06T12:00:00Z', revokedAt: null, expiresAt: null, lastClickedAt: null }
		createShortLink.mockResolvedValue({ data: link })
		const wrapper = await mountSuspended(SharingShortLinkDialog, { props: { open: true }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="short-link-url"]')).not.toBeNull())

		const set = (testid: string, value: string) => {
			const input = document.body.querySelector<HTMLInputElement>(`[data-testid="${testid}"]`)!
			input.value = value
			input.dispatchEvent(new Event('input'))
		}
		set('short-link-url', 'example.com')
		set('short-link-code', 'docs')
		document.body.querySelector<HTMLFormElement>('[data-testid="short-link-form"]')!.requestSubmit()

		await vi.waitFor(() => expect(createShortLink).toHaveBeenCalled())
		expect((createShortLink.mock.calls[0]![0] as { body: unknown }).body).toEqual({ url: 'https://example.com', code: 'docs', expiresAt: null })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="short-link-created"]')).not.toBeNull())
		expect(wrapper.emitted('created')![0]).toEqual([link])
		wrapper.unmount()
	})

	it('shows what is wrong without calling the server', async () => {
		const wrapper = await mountSuspended(SharingShortLinkDialog, { props: { open: true }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="short-link-url"]')).not.toBeNull())
		const input = document.body.querySelector<HTMLInputElement>('[data-testid="short-link-url"]')!
		input.value = 'javascript:alert(1)'
		input.dispatchEvent(new Event('input'))
		document.body.querySelector<HTMLFormElement>('[data-testid="short-link-form"]')!.requestSubmit()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Enter a web address'))
		expect(createShortLink).not.toHaveBeenCalled()
		wrapper.unmount()
	})
})
