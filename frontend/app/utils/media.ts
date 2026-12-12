/** How long a video or audio file plays, as a player shows it: 0:07, 3:25 or 1:02:03. */
export function formatMediaDuration(ms: number | null | undefined): string | null {
	if (ms == null || !Number.isFinite(ms) || ms < 0) return null
	const total = Math.round(ms / 1000)
	const hours = Math.floor(total / 3600)
	const minutes = Math.floor(total / 60) % 60
	const seconds = String(total % 60).padStart(2, '0')
	return hours > 0 ? `${hours}:${String(minutes).padStart(2, '0')}:${seconds}` : `${minutes}:${seconds}`
}

const codecNames: Record<string, string> = {
	h264: 'H.264',
	hevc: 'HEVC',
	vp8: 'VP8',
	vp9: 'VP9',
	av1: 'AV1',
	mpeg4: 'MPEG-4',
	mpeg2video: 'MPEG-2',
	prores: 'ProRes',
	aac: 'AAC',
	mp3: 'MP3',
	opus: 'Opus',
	vorbis: 'Vorbis',
	flac: 'FLAC',
	alac: 'ALAC',
	ac3: 'AC-3',
	eac3: 'E-AC-3',
	mjpeg: 'JPEG',
}

/** A codec's common name, such as H.264 for h264. PCM variants are all PCM. */
export function codecName(codec: string): string {
	if (codec.startsWith('pcm_')) return 'PCM'
	return codecNames[codec] ?? codec.toUpperCase()
}

/** Bits per second in the largest unit that keeps a whole number: 320 kbit/s, 8.4 Mbit/s. */
export function formatBitrate(bps: number, locale?: string): string {
	const format = (n: number, digits: number) => n.toLocaleString(locale, { maximumFractionDigits: digits })
	if (bps >= 1_000_000) return `${format(bps / 1_000_000, 1)} Mbit/s`
	if (bps >= 1000) return `${format(bps / 1000, 0)} kbit/s`
	return `${format(bps, 0)} bit/s`
}

/** Whether a file can be transcribed: audio or video. */
export function isTranscribable(mimeType: string) {
	return mimeType.startsWith('audio/') || mimeType.startsWith('video/')
}
