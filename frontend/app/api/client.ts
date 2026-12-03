import type { CreateClientConfig } from './generated/client.gen'

/**
 * Gives the generated functions the same CSRF header and 401 redirect as `api`. Errors are thrown as the same
 * FetchError, with the problem in `data`, that `problemMessage` reads.
 */
export const createClientConfig: CreateClientConfig = config => ({
	...config,
	...apiFetchOptions,
	headers: { ...csrfHeaders },
	baseUrl: '',
	ignoreResponseError: false,
	throwOnError: true,
})
