import { fromDate, getLocalTimeZone } from '@internationalized/date'

const known = new Map<string, boolean>()

export function browserKnows(timeZone: string) {
	let supported = known.get(timeZone)
	if (supported === undefined) {
		try {
			Intl.DateTimeFormat('en', { timeZone })
			supported = true
		}
		catch {
			supported = false
		}
		known.set(timeZone, supported)
	}
	return supported
}

/** The zone that dates and times show in: the account's, else the server's default. Visitors without an account get their browser's. */
export function accountTimeZone(): string {
	const me = useState<Me | null>('me').value
	const id = me?.timeZone || me?.defaultTimeZone
	return id && browserKnows(id) ? id : getLocalTimeZone()
}

/** A zone with its offset at the given instant, such as "America/Chicago (UTC−06:00)". */
export function zoneAt(iso: string, timeZone = accountTimeZone()): string {
	return browserKnows(timeZone) ? `${timeZone} (${utcOffsetLabel(fromDate(new Date(iso), timeZone).offset / 60_000)})` : timeZone
}

/** The full date and time with the zone and offset, for tooltips. */
export function formatDateDetail(iso: string): string {
	return `${new Date(iso).toLocaleString(formatLocale(), { dateStyle: 'long', timeStyle: 'short', timeZone: accountTimeZone() })} · ${zoneAt(iso)}`
}
