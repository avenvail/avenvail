const returnKey = 'avenvail.returnPath'
const fileLink = /^\/\?file=[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i

const isReturnPath = (path: string) => path === '/connect' || path.startsWith('/connect?') || fileLink.test(path)

/** Remembers a page to come back to after signing in. Only an app's approval page and links to a file. */
export function rememberReturnPath(fullPath: string) {
	if (isReturnPath(fullPath)) sessionStorage.setItem(returnKey, fullPath)
}

/** The page to return to after signing in, once, or null. */
export function takeReturnPath(): string | null {
	const path = sessionStorage.getItem(returnKey)
	sessionStorage.removeItem(returnKey)
	return path && isReturnPath(path) ? path : null
}
