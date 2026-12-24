/** The server's `ToUpperInvariant`: one character stays one character, so `ß` isn't `SS`, and `ı` isn't `I`. */
function upperInvariant(text: string) {
	return Array.from(text, (c) => {
		const upper = c.toUpperCase()
		return c === 'ı' || Array.from(upper).length > 1 ? c : upper
	}).join('')
}

/** Whether the server treats two names as the same folder. */
export function sameFolderName(a: string, b: string) {
	return upperInvariant(a.normalize('NFC')) === upperInvariant(b.normalize('NFC'))
}
