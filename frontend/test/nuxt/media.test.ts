import { describe, expect, it } from 'vitest'
import { codecName, formatBitrate, formatMediaDuration } from '~/utils/media'

describe('media formatting', () => {
	it('shows durations the way players do', () => {
		expect(formatMediaDuration(7_400)).toBe('0:07')
		expect(formatMediaDuration(205_000)).toBe('3:25')
		expect(formatMediaDuration(3_723_000)).toBe('1:02:03')
		expect(formatMediaDuration(null)).toBeNull()
		expect(formatMediaDuration(-1)).toBeNull()
	})

	it('names codecs as people know them', () => {
		expect(codecName('h264')).toBe('H.264')
		expect(codecName('pcm_s16le')).toBe('PCM')
		expect(codecName('newcodec')).toBe('NEWCODEC')
	})

	it('shows bitrates in a readable unit', () => {
		expect(formatBitrate(8_400_000, 'en')).toBe('8.4 Mbit/s')
		expect(formatBitrate(320_000, 'en')).toBe('320 kbit/s')
		expect(formatBitrate(800, 'en')).toBe('800 bit/s')
	})
})
