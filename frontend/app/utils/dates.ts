import { CalendarDate, getLocalTimeZone, parseAbsolute, parseDate, parseDateTime, Time, toCalendarDate, toCalendarDateTime, toZoned, today } from '@internationalized/date'
import { utcOffsetLabel } from './timeZones'

const offsetPattern = /(?:Z|[+-]\d{2}(?::?\d{2})?)$/i

/** An instant as the value of a datetime-local input in the given time zone (the browser's by default), or '' when it isn't one. */
export function localDateTimeInput(iso: string, timeZone = getLocalTimeZone()): string {
	try {
		return toCalendarDateTime(parseAbsolute(iso, timeZone)).toString().slice(0, 16)
	}
	catch {
		return ''
	}
}

/** A datetime-local input value, read in the given time zone (the browser's by default), as a UTC instant. Undefined for a time the clocks skip there. */
export function instantFromLocalInput(value: string, timeZone = getLocalTimeZone()): string | undefined {
	try {
		const wall = parseDateTime(value)
		const at = toZoned(wall, timeZone)
		return toCalendarDateTime(at).compare(wall) === 0 ? at.toAbsoluteString() : undefined
	}
	catch {
		return undefined
	}
}

/** Whether the text is a date and time with its own offset, which needs no time zone to be an instant. */
export function hasOffset(value: string): boolean {
	try {
		return value.includes('T') && offsetPattern.test(value) && !!parseAbsolute(value, 'UTC')
	}
	catch {
		return false
	}
}

/** Keep a local clock reading intact, even in a gap. Only an explicit offset fixes an instant. */
export function waitInputTime(value: string, timeZone: string): { input: string, gap: boolean, offset?: string } {
	try {
		const instant = value.includes('T') && offsetPattern.test(value) ? parseAbsolute(value, timeZone) : null
		const wall = instant ? toCalendarDateTime(instant) : parseDateTime(value)
		const input = wall.toString().slice(0, 16)
		const earlier = toZoned(wall, timeZone, 'earlier')
		if (!instant && toCalendarDateTime(earlier).compare(wall) !== 0) return { input, gap: true }
		if (earlier.offset === toZoned(wall, timeZone, 'later').offset) return { input, gap: false }
		return { input, gap: false, offset: utcOffsetLabel((instant ?? earlier).offset / 60000) }
	}
	catch {
		// An imported value or zone unknown to this browser can still be edited as text.
		return { input: value, gap: false }
	}
}

/** A calendar date from a date-only value or a date and time without an offset (both taken as they are), or an instant (taken in the given time zone). */
export function calendarDate(value: string, timeZone = getLocalTimeZone()): CalendarDate | null {
	try {
		if (!value.includes('T')) return parseDate(value)
		return offsetPattern.test(value) ? toCalendarDate(parseAbsolute(value, timeZone)) : toCalendarDate(parseDateTime(value))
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

/**
 * A wall-clock date, or date and time, written as 2027-01-15 or 2027-01-15T09:00 with no time zone. Anything else,
 * such as a value with seconds or an offset, returns null so it can be edited as text.
 */
export function parseDateOrTime(value: string | undefined): { date: CalendarDate, time?: Time } | null {
	if (!value || (value.length !== 10 && value.length !== 16)) return null
	try {
		if (value.length === 10) return { date: parseDate(value) }
		const at = parseDateTime(value)
		return { date: toCalendarDate(at), time: new Time(at.hour, at.minute) }
	}
	catch {
		return null
	}
}

export function writeDateOrTime(date: CalendarDate, time?: Time): string {
	const day = new CalendarDate(date.year, date.month, date.day).toString()
	return time ? `${day}T${time.toString().slice(0, 5)}` : day
}
