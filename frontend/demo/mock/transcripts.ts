import type { HttpHandler } from 'msw'
import type { DemoFile, DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import type * as Api from '~/api/generated'
import { notFound, on, Problem, query } from './http'
import { requireFile, touch } from './views'

export const transcriptName = 'Transcript'
export const segmentsName = 'Transcript segments'

/** The sample recording the demo ships with, and what the Avenvail Transcription worker would make of it. */
export const sampleRecording = {
	name: 'Garden planning call.mp3',
	durationMs: 47_800,
	model: 'small',
	segments: [
		[0.1, 4.86, 'Okay, let\'s start. This is the weekly planning call for the garden project.'],
		[5.56, 10.76, 'Thanks Maya. The raised beds are built, and the soil arrives on Thursday.'],
		[11.46, 15.41, 'Great. Then we plant the tomatoes and peppers next weekend.'],
		[16.11, 20.97, 'Should we wait for the frost to pass? The forecast says one more cold night.'],
		[21.67, 25.75, 'Good point. Let\'s move planting to the twentieth, to be safe.'],
		[26.45, 30.13, 'Agreed. I\'ll order the drip irrigation kit before Friday.'],
		[30.83, 34.26, 'And I\'ll update the garden plan and share it with everyone.'],
		[34.96, 38.43, 'One more thing. We still need a quote for the fence.'],
		[39.13, 42.46, 'I\'ll ask two contractors this week. Anything else?'],
		[43.16, 47.13, 'No, that\'s it. Thanks, see you next Monday.'],
	] as [number, number, string][],
	notes: [
		'## Summary',
		'The weekly garden project call. The raised beds are built and the soil arrives on Thursday; planting moves to the twentieth because of one more cold night in the forecast.',
		'',
		'## Decisions',
		'- Plant the tomatoes and peppers on the twentieth instead of next weekend.',
		'',
		'## Follow-ups',
		'- Sam: order the drip irrigation kit, before Friday.',
		'- Maya: update the garden plan and share it.',
		'- Maya: ask two contractors for a fence quote, this week.',
	].join('\n'),
}

/** The transcript Avenvail stores for the sample recording. */
export function sampleDocument(createdAt: string): Api.TranscriptDocument {
	const segments = sampleRecording.segments.map(([start, end, text], id) => ({ id, start, end, text, speaker: null, confidence: null, words: null, edited: false }))
	return {
		schema: 1,
		engine: 'whisper.cpp',
		model: sampleRecording.model,
		connection: null,
		sourceBlobId: null,
		createdAt,
		language: 'en',
		languageProbability: 0.98,
		outputLanguage: 'en',
		duration: sampleRecording.durationMs / 1000,
		confidence: null,
		text: textOf(segments),
		segments,
	}
}

/** Plain paragraphs, as the server derives them: a new one at a pause of two seconds, a new speaker, or after about 600 characters. */
export function textOf(segments: readonly Pick<Api.TranscriptSegment, 'start' | 'end' | 'text' | 'speaker'>[]) {
	let text = ''
	let paragraph = 0
	let previous: (typeof segments)[number] | null = null
	for (const segment of segments) {
		if (!segment.text) continue
		if (previous) {
			const split = segment.start - previous.end >= 2 || segment.speaker !== previous.speaker || paragraph >= 600
			text += split ? '\n\n' : ' '
			if (split) paragraph = 0
		}
		text += segment.text
		paragraph += segment.text.length
		previous = segment
	}
	return text
}

interface Stored { document: Api.TranscriptDocument, revision: number, edited: boolean, updatedAt: string }

function stored(file: DemoFile): Stored | null {
	const segments = file.detail.attachments.find(a => a.name === segmentsName && a.provenance.source === 'transcript')
	const raw = segments && file.attachmentTexts[segments.id]?.text
	return raw ? JSON.parse(raw) as Stored : null
}

export function hasTranscript(file: DemoFile) {
	return stored(file) !== null
}

/** The text of the file's transcript, for steps that read it. */
export function transcriptText(file: DemoFile) {
	return stored(file)?.document.text ?? null
}

/** Saves a transcript as the file's Transcript and Transcript segments attachments, as the server does. */
export function attachTranscript(file: DemoFile, ids: [string, string], value: Stored) {
	const at = value.updatedAt
	const provenance: Api.ProvenanceItem = { source: 'transcript', tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at }
	const json = JSON.stringify(value)
	for (const old of file.detail.attachments.filter(a => a.provenance.source === 'transcript' && !ids.includes(a.id))) delete file.attachmentTexts[old.id]
	file.detail.attachments = [
		...file.detail.attachments.filter(a => a.provenance.source !== 'transcript'),
		{ id: ids[0], name: transcriptName, kind: 'text', size: new Blob([value.document.text]).size, contentUrl: `/api/v1/files/${file.detail.id}/attachments/${ids[0]}/content`, createdAt: at, provenance },
		{ id: ids[1], name: segmentsName, kind: 'json', size: new Blob([json]).size, contentUrl: `/api/v1/files/${file.detail.id}/attachments/${ids[1]}/content`, createdAt: at, provenance },
	]
	file.attachmentTexts[ids[0]] = { text: value.document.text, from: null }
	file.attachmentTexts[ids[1]] = { text: json, from: null }
}

/** Gives the seeded sample recording the transcript and media details a server with the workers would have made. */
export function transcribeSample(file: DemoFile) {
	const d = file.detail
	if (d.name !== sampleRecording.name || hasTranscript(file)) return
	d.media = { durationMs: sampleRecording.durationMs, format: 'mp3', videoCodec: null, audioCodec: 'mp3', frameRate: null, bitrate: 32_000, rotation: null, hasAudio: true, audioChannels: 1, sampleRate: 22_050 }
	d.processing = d.processing.filter(p => p.state === 'succeeded')
	for (const [processor, name] of [['avenvail.media.facts', 'Media details'], ['avenvail.transcription.transcribe', 'Transcription']] as const) {
		if (!d.processing.some(p => p.processor === processor)) d.processing.push({ processor, name, state: 'succeeded', error: null, updatedAt: d.createdAt, skipReason: null, errorKind: null })
	}
	attachTranscript(file, [crypto.randomUUID(), crypto.randomUUID()], { document: sampleDocument(d.createdAt), revision: 1, edited: false, updatedAt: d.createdAt })
}

function item(value: Stored, createdAt: string): Api.TranscriptItem {
	const d = value.document
	return {
		revision: value.revision,
		state: 'current',
		edited: value.edited,
		engine: d.engine,
		model: d.model,
		language: d.language,
		outputLanguage: d.outputLanguage,
		duration: d.duration,
		hasTimings: d.segments.length > 0,
		translate: false,
		createdAt,
		updatedAt: value.updatedAt,
		document: d,
	}
}

function require(file: DemoFile) {
	const value = stored(file)
	if (!value) throw new Problem(404, 'transcript_missing', 'This file has no transcript.')
	return value
}

function current(file: DemoFile, revision: number) {
	const value = require(file)
	if (value.revision !== revision) throw new Problem(409, 'transcript_changed', 'The transcript changed since you opened it.')
	return value
}

function save(store: DemoStore, file: DemoFile, value: Stored, document: Api.TranscriptDocument) {
	const ids = file.detail.attachments.filter(a => a.provenance.source === 'transcript').map(a => a.id)
	attachTranscript(file, [ids[0] ?? store.id(), ids[1] ?? store.id()], { document, revision: value.revision + 1, edited: true, updatedAt: store.now() })
	file.detail.revision += 1
	store.changed('files.changed', { fileIds: [file.detail.id], reasons: ['transcript'] })
	return item(stored(file)!, file.detail.createdAt)
}

function time(seconds: number, separator: string) {
	const ms = Math.round(seconds * 1000)
	const pad = (n: number, width = 2) => String(n).padStart(width, '0')
	return `${pad(Math.floor(ms / 3_600_000))}:${pad(Math.floor(ms / 60_000) % 60)}:${pad(Math.floor(ms / 1000) % 60)}${separator}${pad(ms % 1000, 3)}`
}

/** Subtitles as the server writes them: one cue per segment that has text, as plain text. */
export function subtitles(document: Api.TranscriptDocument, format: 'srt' | 'vtt') {
	const cues = document.segments.filter(s => s.text.trim()).sort((a, b) => a.start - b.start || a.id - b.id)
	const block = (text: string) => text.split('\n').map(l => l.trim()).filter(Boolean).join('\n')
	if (format === 'vtt') {
		const escape = (text: string) => text.replaceAll('&', '&amp;').replaceAll('<', '&lt;').replaceAll('>', '&gt;')
		return `WEBVTT\n${cues.map(s => `\n${time(s.start, '.')} --> ${time(s.end, '.')}\n${escape(block(s.text))}\n`).join('')}`
	}
	return cues.map((s, i) => `${i + 1}\n${time(s.start, ',')} --> ${time(s.end, ',')}\n${block(s.text).replaceAll('-->', '\u2192').replaceAll('<', '\u2039').replaceAll('>', '\u203A')}\n`).join('\n')
}

function textResponse(file: DemoFile, body: string, type: string, extension: string, download: boolean) {
	const name = `${file.detail.name.replace(/\.[^.]+$/, '')}.${extension}`
	const headers: Record<string, string> = { 'Content-Type': `${type}; charset=utf-8` }
	if (download) headers['Content-Disposition'] = `attachment; filename="${name.replace(/"/g, '')}"`
	return new Response(body, { headers })
}

export function transcriptHandlers(store: DemoStore): HttpHandler[] {
	const find = (id: string) => requireFile(store, id)
	return [
		on(H.handleGetTranscript, ({ params }) => {
			const file = find(params.fileId)
			return item(require(file), file.detail.createdAt)
		}),
		on(H.handleGetTranscriptVtt, (info) => {
			const file = find(info.params.fileId)
			return textResponse(file, subtitles(require(file).document, 'vtt'), 'text/vtt', 'vtt', query(info).has('download'))
		}),
		on(H.handleGetTranscriptSrt, ({ params }) => {
			const file = find(params.fileId)
			return textResponse(file, subtitles(require(file).document, 'srt'), 'application/x-subrip', 'srt', true)
		}),
		on(H.handleGetTranscriptText, ({ params }) => {
			const file = find(params.fileId)
			return textResponse(file, require(file).document.text, 'text/plain', 'txt', true)
		}),
		on(H.handleEditTranscriptSegment, async ({ params, request }) => {
			const file = find(params.fileId)
			const body = await request.json() as Api.EditSegmentRequest
			const value = current(file, body.revision)
			const text = body.text.trim()
			if (!value.document.segments.some(s => s.id === Number(params.segmentId))) throw notFound('segment')
			const segments = value.document.segments.map(s => s.id === Number(params.segmentId) ? { ...s, text, words: null, confidence: null, edited: true } : s)
			return save(store, file, value, { ...value.document, segments, text: textOf(segments) })
		}),
		on(H.handleEditTranscriptText, async ({ params, request }) => {
			const file = find(params.fileId)
			const body = await request.json() as Api.EditTextRequest
			const value = current(file, body.revision)
			const text = body.text.trim()
			if (!text) throw new Problem(400, 'transcript_text_required', 'Enter the transcript\'s text.')
			if (value.document.segments.length) throw new Problem(409, 'transcript_has_segments', 'This transcript has timings: correct it one segment at a time.')
			return save(store, file, value, { ...value.document, text })
		}),
		on(H.handleDeleteTranscript, (info) => {
			const file = find(info.params.fileId)
			const revision = query(info).get('revision')
			if (revision !== null) current(file, Number(revision))
			else require(file)
			for (const attachment of file.detail.attachments.filter(a => a.provenance.source === 'transcript')) delete file.attachmentTexts[attachment.id]
			file.detail.attachments = file.detail.attachments.filter(a => a.provenance.source !== 'transcript')
			touch(store, file)
			return undefined
		}),
		on(H.handleGetFileTranscription, () => ({ active: null, failed: null })),
	]
}
