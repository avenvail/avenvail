import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import LoginPage from '~/pages/login.vue'
import ConfirmIdentityDialog from '~/components/account/ConfirmIdentityDialog.vue'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const getSignInOptions = vi.mocked(Api.getSignInOptions) as unknown as Mock
const confirmIdentityWithProxy = vi.mocked(Api.confirmIdentityWithProxy) as unknown as Mock

afterEach(() => {
	document.body.innerHTML = ''
	clearNuxtData()
	getSignInOptions.mockReset()
	confirmIdentityWithProxy.mockReset()
})

describe('proxy sign-in', () => {
	it('says on the sign-in page why the proxy did not sign you in', async () => {
		getSignInOptions.mockResolvedValue({ data: { passwordLogin: true, sso: null, proxyError: 'proxy_not_linked' } })
		const wrapper = await mountSuspended(LoginPage)
		await vi.waitFor(() => expect(wrapper.find('[data-testid="proxy-error"]').exists()).toBe(true))
		expect(wrapper.find('[data-testid="proxy-error"]').text()).toContain('there\'s no Avenvail account with your user name')
	})

	it('confirms identity through the proxy when the server offers it', async () => {
		confirmIdentityWithProxy.mockResolvedValue({ data: undefined })
		await mountSuspended(ConfirmIdentityDialog)
		const { result: confirmation, unmount } = await withSetup(() => useIdentityConfirmation())
		let attempts = 0
		const done = confirmation.run(async () => {
			attempts++
			if (attempts === 1) throw Object.assign(new Error('confirm'), { data: { code: 'identity_confirmation_required', args: { password: false, code: false, passkey: false, sso: null, proxy: true } } })
			return 'ok'
		})
		const button = await vi.waitFor(() => {
			const found = [...document.body.querySelectorAll('button')].find(b => b.textContent?.includes('Confirm with your sign-in proxy'))
			expect(found).toBeDefined()
			return found!
		})
		expect(document.body.textContent).not.toContain('Sign out and sign in again')
		button.click()
		expect(await done).toBe('ok')
		expect(confirmIdentityWithProxy).toHaveBeenCalledOnce()
		unmount()
	})
})

describe('proxy identity changes', () => {
	it('reloads the page when the proxy switched accounts, and leaves other conflicts alone', async () => {
		const { handleResponseError } = await import('~/api/client')
		useState('me', () => ({ name: 'admin' }))
		const reload = vi.fn()
		await handleResponseError({ status: 409, _data: { code: 'proxy_identity_changed' } }, reload)
		expect(reload).toHaveBeenCalledOnce()
		expect(useState('me').value).toBeNull()

		useState('me').value = { name: 'dave' }
		await handleResponseError({ status: 409, _data: { code: 'name_taken' } }, reload)
		expect(reload).toHaveBeenCalledOnce()
		expect(useState('me').value).toEqual({ name: 'dave' })
	})
})
