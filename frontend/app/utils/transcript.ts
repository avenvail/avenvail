import type { TranscriptSegment } from '~/api/generated'

/** The segment playing at `time`: the last one that has started, while it hasn't ended or the next hasn't begun. */
export function activeSegmentId(segments: readonly TranscriptSegment[], time: number): number | null {
	let low = 0
	let high = segments.length - 1
	let found = -1
	while (low <= high) {
		const mid = (low + high) >> 1
		if (segments[mid]!.start <= time) {
			found = mid
			low = mid + 1
		}
		else {
			high = mid - 1
		}
	}
	if (found < 0) return null
	const segment = segments[found]!
	const next = segments[found + 1]
	return time < segment.end || (next !== undefined && time < next.start && time - segment.end < 1) ? segment.id : null
}

/** Ids of the segments whose text contains the query, ignoring case. */
export function matchingSegments(segments: readonly TranscriptSegment[], query: string): number[] {
	const needle = query.trim().toLocaleLowerCase()
	if (!needle) return []
	return segments.filter(s => s.text.toLocaleLowerCase().includes(needle)).map(s => s.id)
}

/** Splits text around every match of the query, for highlighting without HTML. */
export function highlightParts(text: string, query: string): { text: string, match: boolean }[] {
	const needle = query.trim().toLocaleLowerCase()
	if (!needle) return [{ text, match: false }]
	const lower = text.toLocaleLowerCase()
	const parts: { text: string, match: boolean }[] = []
	let from = 0
	for (let at = lower.indexOf(needle); at >= 0; at = lower.indexOf(needle, at + needle.length)) {
		if (at > from) parts.push({ text: text.slice(from, at), match: false })
		parts.push({ text: text.slice(at, at + needle.length), match: true })
		from = at + needle.length
	}
	if (from < text.length) parts.push({ text: text.slice(from), match: false })
	return parts
}

/** A timestamp for a segment: m:ss, or h:mm:ss past an hour. */
export function formatTimestamp(seconds: number): string {
	return formatMediaDuration(Math.floor(Math.max(seconds, 0)) * 1000) ?? '0:00'
}

export function seekMedia(media: HTMLMediaElement, seconds: number) {
	media.currentTime = seconds
}

/** Whether an attachment is generated transcript data, shown on the Transcript tab rather than with the file's attachments. */
/** The file processor that transcribes recordings; its runs show in the Transcript tab, not with the previews. */
export const transcriptionProcessor = 'avenvail.transcription.transcribe'

export function isTranscriptAttachment(attachment: { provenance: { source: string } }) {
	return attachment.provenance.source === 'transcript'
}

/** The attachments people and workflows added, without the generated transcript data. */
export function userAttachments<T extends { provenance: { source: string } }>(attachments: readonly T[]): T[] {
	return attachments.filter(a => !isTranscriptAttachment(a))
}
