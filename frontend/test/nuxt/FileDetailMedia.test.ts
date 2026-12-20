import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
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
	type Wrapper = Pick<VueWrapper, 'find' | 'findAll'>
	const group = (w: Wrapper, id: string) => w.find(`[data-testid="properties-${id}"]`)
	const rows = (w: Wrapper, id: string) => group(w, id).findAll('dt').map(dt => [dt.text(), dt.element.nextElementSibling?.textContent?.trim()])
	const groups = (w: Wrapper) => w.findAll('[data-testid="file-properties"] section').map(s => s.find('h3').text())

	it('shows the poster on the player and groups a video\'s properties', async () => {
		getFile.mockResolvedValue({ data: detail({ originalName: 'IMG_0042.MOV', media: { durationMs: 205_000, format: 'mov', videoCodec: 'h264', audioCodec: 'aac', frameRate: 29.97, bitrate: 8_400_000, rotation: 90, hasAudio: true, audioChannels: 2, sampleRate: 48000 } }) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()

		expect(wrapper.find('video').attributes('poster')).toBe('/api/v1/files/v1/thumbnail')
		expect(wrapper.findAll('[role="tab"]').map(t => t.text())).toEqual(['Overview', 'Properties', 'Transcript'])
		expect(groups(wrapper)).toEqual(['General', 'Video', 'Audio', 'Capture'])
		expect(rows(wrapper, 'general')).toEqual([['Type', 'video/mp4'], ['Size', '10 bytes'], ['Original name', 'IMG_0042.MOV'], ['Bitrate', '8.4 Mbit/s']])
		expect(rows(wrapper, 'video')).toEqual([['Dimensions', '1080 × 1920'], ['Duration', '3:25'], ['Frame rate', '29.97 fps'], ['Codec', 'H.264']])
		expect(rows(wrapper, 'audio')).toEqual([['Codec', 'AAC'], ['Channels', 'Stereo'], ['Sample rate', '48 kHz']])
		expect(rows(wrapper, 'capture')[0]![0]).toBe('Recorded')
		expect(wrapper.findAll('[data-testid="file-duration"]')).toHaveLength(1)
		expect(wrapper.find('[data-testid="file-properties"]').text()).not.toMatch(/Unknown|—/)
		wrapper.unmount()
	})

	it('says when a video has no audio, and shows a song\'s cover and audio properties', async () => {
		getFile.mockResolvedValue({ data: detail({ takenAt: null, media: { durationMs: 1000, format: 'mov', videoCodec: 'hevc', audioCodec: null, frameRate: null, bitrate: null, rotation: 0, hasAudio: false, audioChannels: null, sampleRate: null } }) })
		const video = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(groups(video)).toEqual(['General', 'Video', 'Audio'])
		expect(rows(video, 'video')).toEqual([['Dimensions', '1080 × 1920'], ['Duration', '0:01'], ['Codec', 'HEVC']])
		expect(rows(video, 'audio')).toEqual([['Track', 'No audio']])
		video.unmount()

		getFile.mockResolvedValue({ data: detail({ name: 'song.mp3', originalName: 'song.mp3', mimeType: 'audio/mpeg', width: null, height: null, takenAt: null, media: { durationMs: 61_000, format: 'mp3', videoCodec: null, audioCodec: 'mp3', frameRate: null, bitrate: 320_000, rotation: 0, hasAudio: true, audioChannels: 1, sampleRate: 44100 } }) })
		const song = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(song.find('[data-testid="audio-cover"]').attributes('src')).toBe('/api/v1/files/v1/thumbnail')
		expect(groups(song)).toEqual(['General', 'Audio'])
		expect(rows(song, 'general')).toEqual([['Type', 'audio/mpeg'], ['Size', '10 bytes'], ['Bitrate', '320 kbit/s']])
		expect(rows(song, 'audio')).toEqual([['Codec', 'MP3'], ['Channels', 'Mono'], ['Sample rate', '44.1 kHz'], ['Duration', '1:01']])
		song.unmount()
	})

	it('shows the thumbnail of a video the browser can\'t play, such as a MOV', async () => {
		getFile.mockResolvedValue({ data: detail({ name: 'IMG_0042.MOV', mimeType: 'video/quicktime' }) })
		const mov = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(mov.find('video').exists()).toBe(false)
		expect(mov.find('[data-testid="file-thumbnail"]').attributes('src')).toBe('/api/v1/files/v1/thumbnail')
		mov.unmount()

		getFile.mockResolvedValue({ data: detail({ name: 'IMG_0042.MOV', mimeType: 'video/quicktime', thumbnailUrl: null }) })
		const bare = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(bare.find('[data-testid="file-thumbnail"]').exists()).toBe(false)
		expect(bare.text()).toContain('No preview for this file type.')
		bare.unmount()
	})

	it('shows a photo\'s dimensions and when it was taken', async () => {
		getFile.mockResolvedValue({ data: detail({ name: 'cat.jpg', originalName: 'cat.jpg', mimeType: 'image/jpeg', width: 4032, height: 3024 }) })
		const photo = await mountSuspended(FileDetail, { props: { id: 'v1' } })
		await flushPromises()
		expect(groups(photo)).toEqual(['General', 'Image', 'Capture'])
		expect(rows(photo, 'image')).toEqual([['Dimensions', '4032 × 3024']])
		expect(rows(photo, 'capture')[0]![0]).toBe('Taken')
		photo.unmount()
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
