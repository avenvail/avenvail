import { afterEach, describe, expect, it, vi } from 'vitest'
import { formatCompactDate, formatDay, formatNearDate } from '~/composables/useApi'
import { CalendarDate, Time } from '@internationalized/date'
import { calendarDate, daysAgo, instantFromLocalInput, localDateTimeInput, parseDateOrTime, writeDateOrTime } from '~/utils/dates'

describe('datetime-local values', () => {
	it('shows an instant in the given time zone', () => {
		expect(localDateTimeInput('2026-12-04T16:35:00Z', 'America/New_York')).toBe('2026-12-04T11:35')
		expect(localDateTimeInput('2026-12-04T23:30:00-05:00', 'Europe/Berlin')).toBe('2026-12-05T05:30')
	})

	it('shows nothing for text that is not an instant', () => {
		expect(localDateTimeInput('{{ file.createdAt }}', 'UTC')).toBe('')
		expect(localDateTimeInput('2026-12-04T16:35:00', 'UTC')).toBe('')
		expect(localDateTimeInput('2026-02-30T10:00:00Z', 'UTC')).toBe('')
	})

	it('reads input in the given time zone as a UTC instant', () => {
		expect(instantFromLocalInput('2026-12-04T11:35', 'America/New_York')).toBe('2026-12-04T16:35:00.000Z')
		expect(instantFromLocalInput('2026-07-04T11:35', 'America/New_York')).toBe('2026-07-04T15:35:00.000Z')
		expect(instantFromLocalInput('nope', 'UTC')).toBeUndefined()
		expect(instantFromLocalInput('2027-03-14T02:30', 'America/Chicago')).toBeUndefined()
		expect(instantFromLocalInput('2027-03-14T03:00', 'America/Chicago')).toBe('2027-03-14T08:00:00.000Z')
		expect(instantFromLocalInput('2027-11-07T01:30', 'America/Chicago')).toBe('2027-11-07T06:30:00.000Z')
	})

	it('round-trips through a daylight saving change', () => {
		const iso = instantFromLocalInput('2026-03-08T03:30', 'America/New_York')!
		expect(localDateTimeInput(iso, 'America/New_York')).toBe('2026-03-08T03:30')
	})
})

describe('calendar days', () => {
	afterEach(() => vi.useRealTimers())

	it('takes date-only values as they are and instants in the time zone', () => {
		expect(calendarDate('2026-12-04', 'America/Los_Angeles')?.toString()).toBe('2026-12-04')
		expect(calendarDate('2026-12-04T03:00:00Z', 'America/Los_Angeles')?.toString()).toBe('2026-12-03')
		expect(calendarDate('2026-02-30')).toBeNull()
		expect(calendarDate('2026-12-04T23:30:00', 'Pacific/Kiritimati')?.toString()).toBe('2026-12-04')
		expect(calendarDate('2026-12-04T23:30:00.1234567')?.toString()).toBe('2026-12-04')
		expect(calendarDate('2026-12-04T22:00:00-06:00', 'UTC')?.toString()).toBe('2026-12-05')
	})

	it('counts days back to today', () => {
		vi.useFakeTimers({ now: new Date('2026-12-04T12:00:00Z') })
		expect(daysAgo('2026-12-04')).toBe(0)
		expect(daysAgo('2026-12-03')).toBe(1)
		expect(daysAgo('2026-12-04T06:00:00Z', 'UTC')).toBe(0)
		expect(daysAgo('2026-12-02T23:59:00Z', 'UTC')).toBe(2)
	})

	it('labels recent days and formats older ones', () => {
		vi.useFakeTimers({ now: new Date('2026-12-04T12:00:00Z') })
		expect(formatDay('2026-12-04')).toBe('Today')
		expect(formatDay('2026-12-03')).toBe('Yesterday')
		expect(formatDay('2026-11-20')).toMatch(/20/)
		expect(formatDay('2026-11-20')).not.toMatch(/19/)
	})
})

describe('formatCompactDate', () => {
	const now = Date.parse('2026-12-05T12:00:00Z')

	it('shows only the time within a day of now', () => {
		const at = '2026-12-05T18:30:00Z'
		expect(formatCompactDate(at, now)).toBe(new Date(at).toLocaleTimeString(navigator.language, { timeStyle: 'short' }))
	})

	it('shows only the date further away', () => {
		const at = '2026-12-12T18:30:00Z'
		expect(formatCompactDate(at, now)).toBe(new Date(at).toLocaleDateString(navigator.language, { dateStyle: 'medium' }))
	})
})

describe('formatNearDate', () => {
	const now = Date.parse('2026-12-05T12:00:00Z')

	it('says how long until an instant within a day', () => {
		expect(formatNearDate('2026-12-05T14:00:00Z', now)).toBe(new Intl.RelativeTimeFormat(navigator.language, { numeric: 'auto' }).format(2, 'hour'))
	})

	it('shows the month and day this year, and the year otherwise', () => {
		expect(formatNearDate('2026-12-12T12:00:00Z', now)).toBe(new Date('2026-12-12T12:00:00Z').toLocaleDateString(navigator.language, { month: 'short', day: 'numeric' }))
		expect(formatNearDate('2027-01-20T12:00:00Z', now)).toBe(new Date('2027-01-20T12:00:00Z').toLocaleDateString(navigator.language, { dateStyle: 'medium' }))
	})
})

describe('date or date and time values', () => {
	it('reads a date or a wall-clock date and time, and leaves anything else as text', () => {
		expect(parseDateOrTime('2027-01-15')).toEqual({ date: new CalendarDate(2027, 1, 15) })
		expect(parseDateOrTime('2027-01-15T09:30')).toEqual({ date: new CalendarDate(2027, 1, 15), time: new Time(9, 30) })
		for (const text of ['2027-01-15T09:30:00', '2027-01-15T09:30Z', '2027-02-30', '2027-01-15T25:00', '{{ steps.x.due }}', '', undefined])
			expect(parseDateOrTime(text)).toBeNull()
	})

	it('writes a date, or a date and time without a time zone', () => {
		expect(writeDateOrTime(new CalendarDate(2027, 3, 5))).toBe('2027-03-05')
		expect(writeDateOrTime(new CalendarDate(2027, 3, 5), new Time(7, 5))).toBe('2027-03-05T07:05')
	})
})
