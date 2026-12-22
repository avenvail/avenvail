import { fromDate, parseDateTime, toCalendarDate, toCalendarDateTime, toZoned } from '@internationalized/date'
import type { CalendarDateTime, ZonedDateTime } from '@internationalized/date'

/** Intl can resolve aliases like Etc/UTC even when they're absent from the picker. */
export function supportedTimeZone(value: unknown) {
	if (typeof value !== 'string' || !/^[A-Za-z]/.test(value)) return false
	try {
		return !!new Intl.DateTimeFormat('en', { timeZone: value }).resolvedOptions().timeZone
	}
	catch {
		return false
	}
}

/** Local values retain their written day and time. Only an instant needs converting. */
export function workflowDate(value: unknown, timeZone: string) {
	if (typeof value !== 'string') return
	const iso = value.trim()
	if (!/^\d{4}-\d{2}-\d{2}(?:T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,7})?)?(?:Z|[+-]\d{2}:\d{2})?)?$/.test(iso)) return
	try {
		const local = iso.replace(/(?:Z|[+-]\d{2}:\d{2})$/, '')
		const wall = parseDateTime(local)
		return local === iso ? wall : fromDate(new Date(iso), timeZone)
	}
	catch {
		return undefined
	}
}

/** The default disambiguation chooses the first repeated time but moves a gap by its full length.
 * Workflows instead stop at the first valid minute, including for a half-hour DST transition. */
function instant(value: CalendarDateTime | ZonedDateTime, timeZone: string) {
	if ('timeZone' in value) return value
	let wall = value
	let zoned = toZoned(wall, timeZone)
	while (toCalendarDateTime(zoned).compare(wall) > 0) {
		wall = wall.set({ second: 0, millisecond: 0 }).add({ minutes: 1 })
		zoned = toZoned(wall, timeZone)
	}
	return zoned
}

export function compareWorkflowDates(x: unknown, y: unknown, timeZone: string) {
	if (typeof x !== 'string' || typeof y !== 'string') return
	const a = workflowDate(x, timeZone)
	const b = workflowDate(y, timeZone)
	if (!a || !b) return
	if (x.trim().length === 10 || y.trim().length === 10) return toCalendarDate(a).compare(toCalendarDate(b))
	return instant(a, timeZone).compare(instant(b, timeZone))
}

/** The demo skips the wait itself, but reports when it would resume. */
export function simulatedWait(until: unknown, timeZone: string) {
	const value = workflowDate(until, timeZone)
	if (!value) return
	const resolved = instant(value, timeZone)
	const resumeAt = resolved.toAbsoluteString()
	if (resolved.hour === value.hour && resolved.minute === value.minute && resolved.day === value.day) return { resumeAt }
	const requested = value.toDate('UTC').toLocaleString('en-US', { timeZone: 'UTC', dateStyle: 'long', timeStyle: 'short' })
	const adjusted = resolved.toDate().toLocaleString('en-US', { timeZone, timeStyle: 'short' })
	const offset = new Intl.DateTimeFormat('en-US', { timeZone, timeZoneName: 'longOffset' }).formatToParts(resolved.toDate())
		.find(p => p.type === 'timeZoneName')!.value.replace('GMT', 'UTC')
	return { resumeAt, adjustment: `${requested} does not exist in ${timeZone} due to daylight saving time. Adjusted to ${adjusted} (${offset}).` }
}
