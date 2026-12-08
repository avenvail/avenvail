const returnKey = 'avenvail.returnPath'
const returnPaths = ['/connect']

/** Remembers a page to come back to after signing in. Only pages that ask for it, like an app's approval page. */
export function rememberReturnPath(fullPath: string) {
	if (returnPaths.some(p => fullPath === p || fullPath.startsWith(`${p}?`))) sessionStorage.setItem(returnKey, fullPath)
}

/** The page to return to after signing in, once, or null. */
export function takeReturnPath(): string | null {
	const path = sessionStorage.getItem(returnKey)
	sessionStorage.removeItem(returnKey)
	return path && returnPaths.some(p => path === p || path.startsWith(`${p}?`)) ? path : null
}
