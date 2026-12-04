/** Reads a stored preference, or null where storage is unavailable. */
export function readStored(key: string) {
	try {
		return localStorage.getItem(key)
	}
	catch {
		return null
	}
}

export function writeStored(key: string, value: string) {
	try {
		localStorage.setItem(key, value)
	}
	catch { /* storage unavailable */ }
}
