import { mountSuspended } from '@nuxt/test-utils/runtime'
import { getLocalTimeZone } from '@internationalized/date'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppTime } from '#components'

// 11 PM on New Year's Eve in Chicago, already January in UTC and the 1st at 7 PM in Kiritimati.
const instant = '2027-01-01T05:00:00Z'

function signIn(timeZone: string | null, defaultTimeZone = 'UTC') {
	useState<Me | null>('me').value = { id: 'member', role: 'member', name: 'Sam', timeZone, defaultTimeZone, timeZoneNoticePending: false }
}

const plain = (text: string) => text.replace(/\s/g, ' ')

beforeEach(() => {
	vi.spyOn(navigator, 'languages', 'get').mockReturnValue(['en-US'])
})
afterEach(() => {
	vi.useRealTimers()
	vi.restoreAllMocks()
	clearNuxtState()
})

describe('times in the account zone', () => {
	it('follows the account, then the server, and gives visitors their browser\'s zone', () => {
		expect(accountTimeZone()).toBe(getLocalTimeZone())
		signIn(null, 'Pacific/Kiritimati')
		expect(accountTimeZone()).toBe('Pacific/Kiritimati')
		signIn('America/Chicago', 'Pacific/Kiritimati')
		expect(accountTimeZone()).toBe('America/Chicago')
		signIn('Mars/Olympus')
		expect(accountTimeZone()).toBe(getLocalTimeZone())
	})

	it('shows the account\'s day, year and time', () => {
		signIn('America/Chicago')
		expect(plain(formatDate(instant))).toBe('Dec 31, 2026, 11:00 PM')
		expect(formatDateOnly(instant)).toBe('Dec 31, 2026')
		expect(formatNearDate(instant, Date.parse('2027-01-10T12:00:00Z'))).toBe('Dec 31, 2026')
		expect(formatNearDate(instant, Date.parse('2026-12-20T12:00:00Z'))).toBe('Dec 31')
		vi.useFakeTimers({ now: new Date('2027-01-01T12:00:00Z') })
		expect(formatDay(instant)).toBe('Yesterday')
		signIn('Pacific/Kiritimati')
		expect(plain(formatDate(instant))).toBe('Jan 1, 2027, 7:00 PM')
	})

	it('names the zone and the offset on that date in the tooltip', async () => {
		signIn('America/Chicago')
		const wrapper = await mountSuspended(AppTime, { props: { value: '2026-07-05T15:30:00Z' } })
		expect(wrapper.get('time').attributes('datetime')).toBe('2026-07-05T15:30:00Z')
		expect(plain(wrapper.get('time').attributes('title')!)).toBe('July 5, 2026 at 10:30 AM · America/Chicago (UTC\u221205:00)')
		signIn('Asia/Kathmandu')
		await wrapper.vm.$nextTick()
		expect(plain(wrapper.text())).toBe('Jul 5, 2026, 9:15 PM')
	})

	it('reads a custom expiry in the account zone', () => {
		signIn('Asia/Kathmandu')
		expect(expiryInstant(customExpiry, '2027-01-05T09:30')).toBe('2027-01-05T03:45:00.000Z')
		expect(expiryInvalid(customExpiry, '2027-01-05T09:30', Date.parse('2027-01-05T03:44:00Z'))).toBe(false)
		expect(expiryInvalid(customExpiry, '2027-01-05T09:30', Date.parse('2027-01-05T03:46:00Z'))).toBe(true)
	})
})
