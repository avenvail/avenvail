import { describe, expect, it } from 'vitest'
import { customExpiry, expiryInstant, expiryInvalid } from '~/utils/expiry'
import { timeZoneName } from '~/utils/dates'

describe('expiry', () => {
	const now = Date.UTC(2026, 0, 1, 12)

	it('counts preset hours from now and never expires on 0', () => {
		expect(expiryInstant(24, '', now)).toBe('2026-01-02T12:00:00.000Z')
		expect(expiryInstant(0, '2026-01-05T09:30', now)).toBeNull()
		expect(expiryInvalid(24, '', now)).toBe(false)
	})

	it('reads a custom date and time in the given time zone and needs it in the future', () => {
		expect(expiryInstant(customExpiry, '2026-01-05T09:30', now, 'America/Chicago')).toBe('2026-01-05T15:30:00.000Z')
		expect(expiryInvalid(customExpiry, '2026-01-05T09:30', now, 'America/Chicago')).toBe(false)
		expect(expiryInvalid(customExpiry, '', now, 'UTC')).toBe(true)
		expect(expiryInvalid(customExpiry, '2026-01-01T11:00', now, 'UTC')).toBe(true)
	})

	it('refuses a time the clocks skip', () => {
		expect(expiryInvalid(customExpiry, '2027-03-14T02:30', now, 'America/Chicago')).toBe(true)
		expect(expiryInvalid(customExpiry, '2027-03-14T02:30', now, 'UTC')).toBe(false)
	})
})

describe('timeZoneName', () => {
	it('names the zone as it is at the given instant, with its id', () => {
		expect(timeZoneName('America/Chicago', 'en-US', new Date('2026-01-05T15:30:00Z'))).toBe('Central Standard Time (America/Chicago)')
		expect(timeZoneName('America/Chicago', 'en-US', new Date('2026-07-05T15:30:00Z'))).toBe('Central Daylight Time (America/Chicago)')
	})
})
