import { describe, expect, it } from 'vitest'
import { isoDuration, readDuration } from '~/utils/duration'

describe('readDuration', () => {
	it('picks the largest whole unit', () => {
		expect(readDuration('P2D')).toEqual({ amount: 2, unit: 'days' })
		expect(readDuration('PT90M')).toEqual({ amount: 90, unit: 'minutes' })
		expect(readDuration('PT120S')).toEqual({ amount: 2, unit: 'minutes' })
		expect(readDuration('PT45S')).toEqual({ amount: 45, unit: 'seconds' })
		expect(readDuration('PT1M30S')).toEqual({ amount: 90, unit: 'seconds' })
	})

	it('rejects what it can\'t show', () => {
		expect(readDuration('P')).toBeNull()
		expect(readDuration('PT')).toBeNull()
		expect(readDuration('P1W')).toBeNull()
		expect(readDuration('PT1.5S')).toBeNull()
	})
})

describe('isoDuration', () => {
	it('writes each unit', () => {
		expect(isoDuration(30, 'seconds')).toBe('PT30S')
		expect(isoDuration(10, 'minutes')).toBe('PT10M')
		expect(isoDuration(3, 'hours')).toBe('PT3H')
		expect(isoDuration(1, 'days')).toBe('P1D')
	})
})
