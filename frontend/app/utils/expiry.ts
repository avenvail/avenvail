import { getLocalTimeZone } from '@internationalized/date'

/** The expiry option that reads a date and time instead of a number of hours. */
export const customExpiry = -1

/** When a link expires: hours from now (0 never), or the datetime-local value for {@link customExpiry}. */
export function expiryInstant(hours: number, at: string, now = Date.now(), timeZone = getLocalTimeZone()): string | null {
	if (hours === customExpiry) return instantFromLocalInput(at, timeZone) ?? null
	return hours ? new Date(now + hours * 3600_000).toISOString() : null
}

/** Whether a custom expiry is missing or not in the future. */
export function expiryInvalid(hours: number, at: string, now = Date.now(), timeZone = getLocalTimeZone()): boolean {
	if (hours !== customExpiry) return false
	const instant = instantFromLocalInput(at, timeZone)
	return !instant || Date.parse(instant) <= now
}
