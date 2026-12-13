import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { vi } from 'vitest'
import { afterEach, describe, expect, it } from 'vitest'
import FileDetail from '~/components/FileDetail.vue'
import FileThumb from '~/components/files/FileThumb.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getFile = Api.getFile as unknown as Fn

afterEach(() => getFile.mockReset())

function detail(patch: Record<string, unknown>) {
	return {
		id: 'v1', name: 'clip.mp4', mimeType: 'video/mp4', size: 10, revision: 1, contentUrl: '/api/v1/files/v1/content',
		thumbnailUrl: '/api/v1/files/v1/thumbnail', width: 1080, height: 1920, takenAt: '2024-05-06T07:08:09Z',
		processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [], createdBy: null, media: null, ...patch,
	}
}

describe('FileDetail for video and audio', () => {
	it('shows the poster on the player and the media details', async () => {
		getFile.mockResolvedValue({ data: detail({ media: { durationMs: 205_000, format: 'mov', videoCodec: 'h264', audioCodec: 'aac', frameRate: 29.97, bitrate: 8_400_000, rotation: 90, hasAudio: true, audioChannels: 2, sampleRate: 48000 } }) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()

		expect(wrapper.find('video').attributes('poster')).toBe('/api/v1/files/v1/thumbnail')
		expect(wrapper.find('[data-testid="file-duration"]').text()).toBe('3:25')
		expect(wrapper.text()).not.toContain('fps')
		const technical = wrapper.find('[data-testid="section-technical-toggle"]')
		expect(technical.attributes('aria-expanded')).toBe('false')
		expect(technical.text()).toBe('Technical details')
		await technical.trigger('click')
		await flushPromises()
		expect(wrapper.find('[data-testid="file-codecs"]').text()).toBe('H.264 · AAC')
		expect(wrapper.text()).toContain('29.97 fps')
		expect(wrapper.text()).toContain('8.4 Mbit/s')
		expect(wrapper.text()).toContain('Recorded')
		expect(wrapper.findAll('[role="tab"]').map(t => t.text())).toEqual(['Details', 'Transcript'])
		wrapper.unmount()
	})

	it('says when a video has no sound, and shows a song\'s cover', async () => {
		getFile.mockResolvedValue({ data: detail({ media: { durationMs: 1000, format: 'mov', videoCodec: 'hevc', audioCodec: null, frameRate: null, bitrate: null, rotation: 0, hasAudio: false, audioChannels: null, sampleRate: null } }) })
		const video = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		await video.find('[data-testid="section-technical-toggle"]').trigger('click')
		await flushPromises()
		expect(video.find('[data-testid="file-codecs"]').text()).toBe('HEVC · no sound')
		video.unmount()

		getFile.mockResolvedValue({ data: detail({ name: 'song.mp3', mimeType: 'audio/mpeg', width: null, height: null, takenAt: null }) })
		const song = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(song.find('[data-testid="audio-cover"]').attributes('src')).toBe('/api/v1/files/v1/thumbnail')
		expect(song.find('[data-testid="section-technical-toggle"]').exists()).toBe(false)
		song.unmount()
	})

	it('says a file waits for a connection without offering to run it', async () => {
		getFile.mockResolvedValue({ data: detail({ thumbnailUrl: null, processing: [{ processor: 'avenvail.media.poster', name: 'Video thumbnails', state: 'skipped', error: null, updatedAt: '2026-12-07T00:00:00Z', skipReason: 'needs_connection', errorKind: null }] }) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()

		const note = wrapper.find('[data-testid="processing-skipped"]')
		expect(note.text()).toContain('Video thumbnails is waiting for a connection.')
		expect(note.find('button').exists()).toBe(false)
		wrapper.unmount()
	})

	it('puts a video\'s length on its card', async () => {
		const wrapper = await mountSuspended(FileThumb, { props: { file: { id: 'v1', mimeType: 'video/mp4', contentUrl: '/c', thumbnailUrl: '/t', durationMs: 7_400 } } })
		expect(wrapper.find('[data-testid="file-duration"]').text()).toBe('0:07')
		const compact = await mountSuspended(FileThumb, { props: { file: { id: 'v1', mimeType: 'video/mp4', contentUrl: '/c', thumbnailUrl: '/t', durationMs: 7_400 }, compact: true } })
		expect(compact.find('[data-testid="file-duration"]').exists()).toBe(false)
	})
})
