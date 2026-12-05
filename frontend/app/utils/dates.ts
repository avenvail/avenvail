import { getLocalTimeZone, parseAbsolute, parseDate, parseDateTime, toCalendarDate, toCalendarDateTime, toZoned, today } from '@internationalized/date'
import type { CalendarDate } from '@internationalized/date'

/** An instant as the value of a datetime-local input in the browser's time zone, or '' when it isn't one. */
export function localDateTimeInput(iso: string, timeZone = getLocalTimeZone()): string {
	try {
		return toCalendarDateTime(parseAbsolute(iso, timeZone)).toString().slice(0, 16)
	}
	catch {
		return ''
	}
}

/** A datetime-local input value, read in the browser's time zone, as a UTC instant. */
export function instantFromLocalInput(value: string, timeZone = getLocalTimeZone()): string | undefined {
	try {
		return toZoned(parseDateTime(value), timeZone).toAbsoluteString()
	}
	catch {
		return undefined
	}
}

/** A calendar date from a date-only value (taken as it is) or an instant (taken in the given time zone). */
export function calendarDate(value: string, timeZone = getLocalTimeZone()): CalendarDate | null {
	try {
		return value.includes('T') ? toCalendarDate(parseAbsolute(value, timeZone)) : parseDate(value)
	}
	catch {
		return null
	}
}

/** Whole days from the date to today: 0 for today, 1 for yesterday. Date-only values are compared with today in UTC. */
export function daysAgo(value: string, timeZone = getLocalTimeZone()): number | null {
	const date = calendarDate(value, timeZone)
	if (!date) return null
	return today(value.includes('T') ? timeZone : 'UTC').compare(date)
}

/** A time zone's long name at the given instant with its IANA id, like "Central Standard Time (America/Chicago)". */
export function timeZoneName(timeZone = getLocalTimeZone(), locale?: string, at = new Date()): string {
	const name = new Intl.DateTimeFormat(locale, { timeZone, timeZoneName: 'long' }).formatToParts(at).find(p => p.type === 'timeZoneName')?.value
	return !name || name === timeZone ? timeZone : `${name} (${timeZone})`
}
