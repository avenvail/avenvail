import { CalendarDate, getLocalTimeZone, parseAbsolute, parseDate, parseDateTime, Time, toCalendarDate, toCalendarDateTime, toZoned, today } from '@internationalized/date'

const dateOrTimePattern = /^(\d{4})-(\d{2})-(\d{2})(?:T(\d{2}):(\d{2}))?$/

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

/**
 * A wall-clock date, or date and time, written as 2027-01-15 or 2027-01-15T09:00 with no time zone. Anything else,
 * such as a value with seconds or an offset, returns null so it can be edited as text.
 */
export function parseDateOrTime(value: string | undefined): { date: CalendarDate, time?: Time } | null {
	const match = value ? dateOrTimePattern.exec(value) : null
	if (!match) return null
	try {
		const date = parseDate(value!.slice(0, 10))
		if (match[4] === undefined) return { date }
		const hour = Number(match[4])
		const minute = Number(match[5])
		return hour < 24 && minute < 60 ? { date, time: new Time(hour, minute) } : null
	}
	catch {
		return null
	}
}

export function writeDateOrTime(date: CalendarDate, time?: Time): string {
	const day = new CalendarDate(date.year, date.month, date.day).toString()
	return time ? `${day}T${String(time.hour).padStart(2, '0')}:${String(time.minute).padStart(2, '0')}` : day
}
