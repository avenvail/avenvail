import { afterEach, describe, expect, it, vi } from 'vitest'
import { posterTime, renderTimeoutMs, videoThumbnail } from '../../../demo/mock/videoThumbnails'

describe('demo video thumbnails', () => {
	afterEach(() => {
		vi.useRealTimers()
		vi.restoreAllMocks()
	})

	it('takes the frame a tenth of the way in, within the video', () => {
		expect(posterTime(Number.NaN)).toBe(0)
		expect(posterTime(1.5)).toBe(0)
		expect(posterTime(5)).toBe(1)
		expect(posterTime(100)).toBe(10)
	})

	it('gives up on a video the browser never loads and lets it go', async () => {
		vi.useFakeTimers()
		vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:stuck')
		const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
		const create = vi.spyOn(document, 'createElement')

		const thumbnail = videoThumbnail('stuck-video', new Blob(['not really a video'], { type: 'video/mp4' }))
		await vi.advanceTimersByTimeAsync(renderTimeoutMs)

		expect(await thumbnail).toBeNull()
		expect(revoke).toHaveBeenCalledWith('blob:stuck')
		const video = create.mock.results.find(r => r.value instanceof HTMLVideoElement)!.value as HTMLVideoElement
		expect(video.hasAttribute('src')).toBe(false)
	})
})
