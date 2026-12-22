import { afterEach, describe, expect, it, vi } from 'vitest'
import { flushPromises } from '@vue/test-utils'
import * as Api from '~/api/generated'
import { timeZoneList, withSetup } from './helpers'

const listZones = vi.mocked(Api.listTimeZones) as unknown as ReturnType<typeof vi.fn>

afterEach(() => {
	clearNuxtState()
	listZones.mockReset()
})

describe('shared time zone picker', () => {
	it('uses server offsets and keeps aliases out of the list even when inherited', async () => {
		const zones = timeZoneList()
		zones.data.items = [
			{ id: 'UTC', offsetMinutes: 0 },
			{ id: 'Asia/Kathmandu', offsetMinutes: 345 },
			{ id: 'America/Chicago', offsetMinutes: -360 },
			{ id: 'Australia/Lord_Howe', offsetMinutes: 630 },
		]
		listZones.mockResolvedValue(zones)
		const me = useState<Me>('me')
		me.value = { id: 'member', role: 'member', name: 'Sam', timeZone: 'Etc/UTC', defaultTimeZone: 'Europe/London', timeZoneNoticePending: false }
		const { result, unmount } = await withSetup(() => [useTimeZones(), useTimeZones()] as const)
		await flushPromises()
		const [picker, other] = result
		expect(listZones).toHaveBeenCalledTimes(1)
		expect(picker.serverZone.value).toBe('Europe/London')
		expect(other.accountZone.value).toBe('Etc/UTC')
		expect(picker.label('Etc/UTC')).toBe('Etc/UTC (UTC+00:00)')
		expect(picker.label('Australia/Lord_Howe')).toBe('Australia/Lord_Howe (UTC+10:30)')
		expect(picker.label('America/Chicago')).toBe('America/Chicago (UTC\u221206:00)')
		expect(picker.label('Asia/Kathmandu')).toBe('Asia/Kathmandu (UTC+05:45)')
		expect(picker.items.value).toEqual(zones.data.items)
		me.value.timeZone = null
		expect(other.accountZone.value).toBe('Europe/London')
		expect(other.accountSource.value).toBe('server')
		unmount()
	})

	it('matches browser spellings only to an available server zone', () => {
		const kathmandu = Intl.DateTimeFormat('en', { timeZone: 'Asia/Kathmandu' }).resolvedOptions().timeZone
		expect(detectedTimeZone(['UTC', 'Asia/Kathmandu'], kathmandu)).toBe('Asia/Kathmandu')
		expect(detectedTimeZone(['UTC'], 'Pacific/Kiritimati')).toBeNull()
		expect(detectedTimeZone(['UTC'], 'UTC')).toBe('UTC')
	})

	it('allows retrying an unavailable catalog', async () => {
		listZones.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce(timeZoneList())
		const { result, unmount } = await withSetup(useTimeZones)
		await flushPromises()
		expect(result.failed.value).toBe(true)
		expect(result.detected.value).toBeNull()
		await result.load()
		expect(result.failed.value).toBe(false)
		expect(result.items.value).toHaveLength(1)
		unmount()
	})
})
