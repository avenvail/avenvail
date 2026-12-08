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

function once(target: HTMLVideoElement, event: string) {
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
