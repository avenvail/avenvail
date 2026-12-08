import type * as Api from '~/api/generated'

const maxEdge = 1280
export const renderTimeoutMs = 10_000
const cache = new Map<string, Promise<Blob | null>>()

/** The server asks its media worker for a poster; the demo takes a frame a tenth of the way in with the browser's own player, once per upload. */
export function videoThumbnail(id: string, video: Blob): Promise<Blob | null> {
	let thumbnail = cache.get(id)
	if (!thumbnail) {
		thumbnail = render(video).catch(() => null)
		cache.set(id, thumbnail)
	}
	return thumbnail
}

export function posterTime(duration: number) {
	if (!Number.isFinite(duration) || duration < 2) return 0
	return Math.min(Math.max(duration * 0.1, 1), duration - 1)
}

/** What the media worker reads from a video or audio file, as far as the browser's player can tell: length and picture size, not codecs. */
export async function readMedia(blob: Blob, type: string): Promise<{ media: Api.MediaInfo, width: number | null, height: number | null } | null> {
	if (!type.startsWith('video/') && !type.startsWith('audio/')) return null
	const url = URL.createObjectURL(blob)
	const player = document.createElement(type.startsWith('video/') ? 'video' : 'audio')
	player.preload = 'metadata'
	let timer: ReturnType<typeof setTimeout> | undefined
	const deadline = new Promise<never>((_, reject) => {
		timer = setTimeout(() => reject(new Error('The file took too long to read.')), renderTimeoutMs)
	})
	try {
		const loaded = once(player, 'loadedmetadata')
		player.src = url
		await Promise.race([loaded, deadline])
		const video = player instanceof HTMLVideoElement && player.videoWidth > 0 ? player : null
		const format = type.slice(type.indexOf('/') + 1).replace(/^quicktime$/, 'mov')
		return {
			media: {
				durationMs: Number.isFinite(player.duration) ? Math.round(player.duration * 1000) : null,
				format,
				videoCodec: null,
				audioCodec: null,
				frameRate: null,
				bitrate: null,
				rotation: null,
				hasAudio: null,
				audioChannels: null,
				sampleRate: null,
			},
			width: video?.videoWidth ?? null,
			height: video?.videoHeight ?? null,
		}
	}
	catch {
		return null
	}
	finally {
		clearTimeout(timer)
		player.removeAttribute('src')
		player.load()
		URL.revokeObjectURL(url)
	}
}

function once(target: HTMLMediaElement, event: string) {
	return new Promise<void>((resolve, reject) => {
		target.addEventListener(event, () => resolve(), { once: true })
		target.addEventListener('error', () => reject(new Error('The video could not be read.')), { once: true })
	})
}

/** Gives up when the browser never finishes loading or seeking, so the card keeps its icon and the video is let go. */
async function render(blob: Blob) {
	const url = URL.createObjectURL(blob)
	const video = document.createElement('video')
	video.muted = true
	video.preload = 'auto'
	video.playsInline = true
	let timer: ReturnType<typeof setTimeout> | undefined
	const deadline = new Promise<never>((_, reject) => {
		timer = setTimeout(() => reject(new Error('The video took too long to read.')), renderTimeoutMs)
	})
	try {
		return await Promise.race([frame(video, url), deadline])
	}
	finally {
		clearTimeout(timer)
		video.removeAttribute('src')
		video.load()
		URL.revokeObjectURL(url)
	}
}

async function frame(video: HTMLVideoElement, url: string) {
	const loaded = once(video, 'loadeddata')
	video.src = url
	await loaded
	const seeked = once(video, 'seeked')
	video.currentTime = posterTime(video.duration)
	await seeked
	const scale = Math.min(1, maxEdge / Math.max(video.videoWidth, video.videoHeight))
	const canvas = document.createElement('canvas')
	canvas.width = Math.max(1, Math.round(video.videoWidth * scale))
	canvas.height = Math.max(1, Math.round(video.videoHeight * scale))
	canvas.getContext('2d')!.drawImage(video, 0, 0, canvas.width, canvas.height)
	return await new Promise<Blob | null>(resolve => canvas.toBlob(resolve, 'image/webp', 0.8))
}
