import type { CreateClientConfig } from './generated/client.gen'

/** Every unsafe request must carry this header (CSRF control, docs/adr/0003). */
export const csrfHeaders = { 'X-Avenvail-Request': '1' } as const

/**
 * Setup for the generated functions: the CSRF header, the session cookie and a redirect to sign-in on a 401.
 * Errors are thrown as ofetch's FetchError, with the problem in `data`, which `problemMessage` reads.
 */
export const accountHeaderName = 'X-Avenvail-User'
export const accountChanged = 'account_changed'

/** The account this page loaded. After the server reports a change it stays bound to that account until the reload. */
export function loadedAccount(): string | null {
	return useState<string | null>('lost-account', () => null).value ?? useState<Me | null>('me').value?.id ?? null
}

/** Names the account this page loaded, so the server refuses requests once the browser's session belongs to someone else. */
export function accountHeaders(): Record<string, string> {
	const id = loadedAccount()
	return id ? { [accountHeaderName]: id } : {}
}

/** Adds the loaded account to a URL for requests that can't send headers, such as the live stream. */
export function withAccount(url: string): string {
	const id = loadedAccount()
	return id ? `${url}${url.includes('?') ? '&' : '?'}account=${encodeURIComponent(id)}` : url
}

export function isAccountChanged(response: { status: number, _data?: unknown }): boolean {
	return response.status === 409 && (response._data as { code?: string } | null | undefined)?.code === accountChanged
}

export const createClientConfig: CreateClientConfig = config => ({
	...config,
	baseUrl: '',
	credentials: 'same-origin',
	headers: { ...csrfHeaders },
	ignoreResponseError: false,
	throwOnError: true,
	onRequest({ options }) {
		for (const [name, value] of Object.entries(accountHeaders())) options.headers.set(name, value)
	},
	onResponseError: ({ response }) => handleResponseError(response),
})

/**
 * A 401 sends the person to sign in. When the browser's session now belongs to another account (a sign-in proxy
 * switched it, or another tab signed in), the page reloads so nothing from the previous account stays on screen
 * or in pending shares.
 */
export async function handleResponseError(response: { status: number, _data?: unknown }) {
	if (isAccountChanged(response)) {
		useState<string | null>('lost-account', () => null).value = loadedAccount() ?? 'signed-out'
		useState<Me | null>('me').value = null
		if ('caches' in window) await clearAllSharedItems().catch(() => {})
		reloadNuxtApp({ force: true, persistState: false })
		return
	}
	if (response.status === 401 && !['/login', '/setup', '/join'].includes(useRoute().path)) {
		useState<Me | null>('me').value = null
		await navigateTo('/login')
	}
}
