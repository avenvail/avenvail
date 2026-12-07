import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ClientsPage from '~/pages/settings/clients.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => fn as Fn

afterEach(() => {
	document.body.innerHTML = ''
	mocked(Api.getInstance).mockReset()
	mocked(Api.createToken).mockReset()
	clearNuxtData('instance')
})

describe('upload clients page', () => {
	it('offers the share page link before the token is created and keeps the choice', async () => {
		mocked(Api.getInstance).mockResolvedValue({ data: { baseUrl: 'https://files.example.test', uploadUrl: 'https://files.example.test/api/v1/uploads', shortLinkUrl: 'https://files.example.test/api/v1/short-links' } })
		mocked(Api.createToken).mockImplementation(async (options: unknown) => ({ data: { id: 't', name: 'ShareX', token: 'avn_x', scopes: (options as { body: { scopes: string[] } }).body.scopes, createdAt: '2026-12-07T00:00:00Z', expiresAt: null } }))
		const wrapper = await mountSuspended(ClientsPage, { attachTo: document.body })

		document.body.querySelector<HTMLButtonElement>('[role="radio"][value="page"]')!.click()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Links expire'))
		document.body.querySelector<HTMLFormElement>('form')!.requestSubmit()

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="copied-link"]')).not.toBeNull())
		expect(mocked(Api.createToken).mock.calls[0]![0]).toMatchObject({ body: { scopes: ['upload:create', 'shares:create'] } })
		expect(document.body.querySelector<HTMLButtonElement>('[data-testid="copied-link"] [role="radio"][aria-checked="true"]')!.value).toBe('page')
		wrapper.unmount()
	})
})
