import type { Definition } from '../../../demo/mock/engine'
import { describe, expect, it } from 'vitest'
import { startRunAsync } from '../../../demo/mock/engine'
import { sampleRecording, subtitles } from '../../../demo/mock/transcripts'
import { demoApi, demoResponse, demoStore, fileNamed } from './helpers'

describe('demo transcripts', () => {
	it('gives the sample recording its transcript, media details and captions', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, sampleRecording.name)
		const detail = (await api('GET', `/api/v1/files/${file.detail.id}`)).body
		expect(detail.media.durationMs).toBe(sampleRecording.durationMs)
		expect(detail.attachments.filter((a: { provenance: { source: string } }) => a.provenance.source === 'transcript').map((a: { name: string }) => a.name)).toEqual(['Transcript', 'Transcript segments'])
		expect(detail.processing.every((p: { state: string }) => p.state === 'succeeded')).toBe(true)

		const transcript = (await api('GET', `/api/v1/files/${file.detail.id}/transcript`)).body
		expect(transcript).toMatchObject({ revision: 1, state: 'current', hasTimings: true, language: 'en' })
		expect(transcript.document.segments).toHaveLength(sampleRecording.segments.length)
		const vtt = await (await demoResponse(store, `http://localhost/api/v1/files/${file.detail.id}/transcript.vtt`))!.text()
		expect(vtt.startsWith('WEBVTT\n\n00:00:00.100 --> 00:00:04.860\nOkay, let\'s start.')).toBe(true)

		const found = (await api('GET', `/api/v1/files?q=${encodeURIComponent('drip irrigation')}&recursive=true&limit=100`)).body.items
		expect(found.map((f: { id: string }) => f.id)).toEqual([file.detail.id])
	})

	it('takes corrections like the server: segment by segment, with revisions', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, sampleRecording.name)
		const edited = await api('PATCH', `/api/v1/files/${file.detail.id}/transcript/segments/1`, { revision: 1, text: 'Thanks Maya. The raised beds are finished.' })
		expect(edited.status).toBe(200)
		expect(edited.body).toMatchObject({ revision: 2, edited: true })
		expect(edited.body.document.segments[1]).toMatchObject({ text: 'Thanks Maya. The raised beds are finished.', edited: true })
		expect(edited.body.document.text).toContain('raised beds are finished.')
		expect((await api('PATCH', `/api/v1/files/${file.detail.id}/transcript/segments/1`, { revision: 1, text: 'Stale' })).body.code).toBe('transcript_changed')
		expect((await api('PATCH', `/api/v1/files/${file.detail.id}/transcript/text`, { revision: 2, text: 'All of it' })).body.code).toBe('transcript_has_segments')

		expect((await api('DELETE', `/api/v1/files/${file.detail.id}/transcript?revision=2`)).status).toBe(204)
		expect((await api('GET', `/api/v1/files/${file.detail.id}/transcript`)).body.code).toBe('transcript_missing')
		expect(Object.keys(file.attachmentTexts).filter(id => !file.detail.attachments.some(a => a.id === id))).toEqual([])
	})

	it('runs the meeting notes template on the sample recording with its transcript', async () => {
		const store = demoStore()
		const api = demoApi(store)
		const file = fileNamed(store, sampleRecording.name)
		const workflow = store.state.workflows.find(w => w.workflow.name === 'Meeting notes from a recording')!
		await startRunAsync(store, workflow, JSON.parse(JSON.stringify(workflow.published)) as Definition, file, { test: false, delayMs: 0 }).done
		const run = store.state.runs.find(r => r.run.workflowId === workflow.workflow.id)!
		expect(run.run.state).toBe('succeeded')
		expect(run.steps.find(s => s.stepId === 'transcribe')).toMatchObject({ state: 'succeeded', port: 'next' })
		expect(run.steps.find(s => s.stepId === 'fits')).toMatchObject({ port: 'true' })
		const detail = (await api('GET', `/api/v1/files/${file.detail.id}`)).body
		const notes = detail.attachments.find((a: { name: string }) => a.name === 'Meeting notes')
		expect(await (await demoResponse(store, `http://localhost${notes.contentUrl}`))!.text()).toContain('drip irrigation kit')
		expect(store.state.folders.find(f => f.id === detail.folderId)!.name).toBe('Planning')
	})

	it('writes subtitles the way the server does', () => {
		const document = { segments: [{ id: 0, start: 1, end: 2.5, text: 'a <b> & c', speaker: null, confidence: null, words: null, edited: false }] } as never
		expect(subtitles(document, 'vtt')).toBe('WEBVTT\n\n00:00:01.000 --> 00:00:02.500\na &lt;b&gt; &amp; c\n')
		expect(subtitles(document, 'srt')).toBe('1\n00:00:01,000 --> 00:00:02,500\na ‹b› & c\n')
	})
})
