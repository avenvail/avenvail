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
	async onResponseError({ response }) {
		if (response.status === 401 && !['/login', '/setup', '/join'].includes(useRoute().path)) {
			useState<Me | null>('me').value = null
			await navigateTo('/login')
		}
	},
})
