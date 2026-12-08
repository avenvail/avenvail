import type { CreateClientConfig } from './generated/client.gen'

/** Every unsafe request must carry this header (CSRF control, docs/adr/0003). */
export const csrfHeaders = { 'X-Avenvail-Request': '1' } as const

/**
 * Setup for the generated functions: the CSRF header, the session cookie and a redirect to sign-in on a 401.
 * Errors are thrown as ofetch's FetchError, with the problem in `data`, which `problemMessage` reads.
 */
export const createClientConfig: CreateClientConfig = config => ({
	...config,
	baseUrl: '',
	credentials: 'same-origin',
	headers: { ...csrfHeaders },
	ignoreResponseError: false,
	throwOnError: true,
	onResponseError: ({ response }) => handleResponseError(response),
})

export const proxyIdentityChanged = 'proxy_identity_changed'

/**
 * A 401 sends the person to sign in. When the sign-in proxy switched the browser to another account, the write was
 * refused and the page reloads, so nothing from the previous account stays on screen or in pending shares.
 */
export async function handleResponseError(response: { status: number, _data?: unknown }, reload: () => void = () => window.location.reload()) {
	if (response.status === 409 && (response._data as { code?: string } | undefined)?.code === proxyIdentityChanged) {
		useState<Me | null>('me').value = null
		if ('caches' in window) await clearAllSharedItems().catch(() => {})
		reload()
		return
	}
	if (response.status === 401 && !['/login', '/setup', '/join'].includes(useRoute().path)) {
		useState<Me | null>('me').value = null
		await navigateTo('/login')
	}
}
