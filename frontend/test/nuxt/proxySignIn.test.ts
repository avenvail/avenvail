import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import LoginPage from '~/pages/login.vue'
import ConfirmIdentityDialog from '~/components/account/ConfirmIdentityDialog.vue'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

const { reloadNuxtApp } = vi.hoisted(() => ({ reloadNuxtApp: vi.fn() }))
mockNuxtImport('reloadNuxtApp', () => reloadNuxtApp)

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const getSignInOptions = vi.mocked(Api.getSignInOptions) as unknown as Mock
const confirmIdentityWithProxy = vi.mocked(Api.confirmIdentityWithProxy) as unknown as Mock
const getInstance = vi.mocked(Api.getInstance) as unknown as Mock

afterEach(() => {
	document.body.innerHTML = ''
	clearNuxtData()
	getSignInOptions.mockReset()
	confirmIdentityWithProxy.mockReset()
	getInstance.mockReset()
	vi.unstubAllGlobals()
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

describe('account changes', () => {
	afterEach(() => {
		reloadNuxtApp.mockReset()
		vi.unstubAllGlobals()
		clearNuxtState(['me', 'lost-account'])
		localStorage.clear()
	})

	function refuseEverything() {
		const sent: { method: string, url: string, headers: Record<string, string> }[] = []
		class FakeXhr {
			status = 0
			responseText = ''
			upload = { onprogress: null }
			onload: (() => void) | null = null
			private request = { method: '', url: '', headers: {} as Record<string, string> }
			open(method: string, url: string) {
				this.request.method = method
				this.request.url = url
			}

			setRequestHeader(name: string, value: string) {
				this.request.headers[name] = value
			}

			send() {
				sent.push(this.request)
				this.status = 409
				this.responseText = JSON.stringify({ code: 'account_changed' })
				queueMicrotask(() => this.onload?.())
			}
		}
		vi.stubGlobal('XMLHttpRequest', FakeXhr)
		getInstance.mockResolvedValue({ data: { uploadChunkBytes: 1 } })
		return sent
	}

	it('reloads the page when the browser now belongs to another account, and leaves other conflicts alone', async () => {
		const { handleResponseError } = await import('~/api/client')
		useState('me', () => ({ id: 'a', name: 'admin' }))
		await handleResponseError({ status: 409, _data: { code: 'account_changed' } })
		expect(reloadNuxtApp).toHaveBeenCalledOnce()
		expect(useState('me').value).toBeNull()

		useState('me').value = { id: 'd', name: 'dave' }
		await handleResponseError({ status: 409, _data: { code: 'name_taken' } })
		expect(reloadNuxtApp).toHaveBeenCalledOnce()
		expect(useState('me').value).toEqual({ id: 'd', name: 'dave' })
	})

	it('names the loaded account on uploads and reloads when the upload is refused', async () => {
		const sent = refuseEverything()
		useState<{ id: string, name: string } | null>('me', () => null).value = { id: 'loaded-id', name: 'admin' }
		const { result } = uploadFile(new File(['x'], 'x.txt'), () => {})
		await expect(result).rejects.toThrow()
		expect(sent[0]?.headers['X-Avenvail-User']).toBe('loaded-id')
		await vi.waitFor(() => expect(reloadNuxtApp).toHaveBeenCalledOnce())
	})

	it('stops a resumed upload instead of starting a new one, and stays bound to the loaded account until the reload', async () => {
		const sent = refuseEverything()
		useState<{ id: string, name: string } | null>('me', () => null).value = { id: 'loaded-id', name: 'admin' }
		const file = new File(['abc'], 'big.bin')
		localStorage.setItem(uploadSessionKey(file, null, null), 'saved-session')
		const { result } = uploadFile(file, () => {})
		await expect(result).rejects.toThrow()
		expect(sent.map(r => `${r.method} ${r.url}`)).toEqual(['GET /api/v1/upload-sessions/saved-session'])
		await vi.waitFor(() => expect(reloadNuxtApp).toHaveBeenCalledOnce())

		const { accountHeaders, withAccount } = await import('~/api/client')
		expect(useState('me').value).toBeNull()
		expect(accountHeaders()).toEqual({ 'X-Avenvail-User': 'loaded-id' })
		expect(withAccount('/api/v1/events')).toBe('/api/v1/events?account=loaded-id')
	})

	it('names the loaded account on the live stream', async () => {
		const { withAccount } = await import('~/api/client')
		expect(withAccount('/api/v1/events')).toBe('/api/v1/events')
		useState<{ id: string, name: string } | null>('me', () => null).value = { id: 'a b', name: 'admin' }
		expect(withAccount('/api/v1/events')).toBe('/api/v1/events?account=a%20b')
	})
})
