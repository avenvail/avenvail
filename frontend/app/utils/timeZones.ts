export function utcOffsetLabel(minutes: number) {
	const hours = Math.floor(Math.abs(minutes) / 60).toString().padStart(2, '0')
	const rest = (Math.abs(minutes) % 60).toString().padStart(2, '0')
	return `UTC${minutes < 0 ? '\u2212' : '+'}${hours}:${rest}`
}

/** Some browsers report an older name, e.g. Asia/Katmandu instead of Asia/Kathmandu. */
export function detectedTimeZone(ids: string[], browserZone = Intl.DateTimeFormat().resolvedOptions().timeZone) {
	if (ids.includes(browserZone)) return browserZone
	return ids.find((timeZone) => {
		try {
			return Intl.DateTimeFormat('en', { timeZone }).resolvedOptions().timeZone === browserZone
		}
		catch {
			// The server can know newer IANA names than the browser.
			return false
		}
	}) ?? null
}
