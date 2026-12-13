import { flushPromises } from '@vue/test-utils'
import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import TranscribeDialog from '~/components/transcription/TranscribeDialog.vue'
import TranscriptTab from '~/components/transcription/TranscriptTab.vue'
import FileDetail from '~/components/FileDetail.vue'
import * as Api from '~/api/generated'
import type { TranscribeOptions, TranscriptionConnectionItem } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getOptions = Api.getTranscribeOptions as unknown as Fn
const transcribe = Api.transcribeFile as unknown as Fn
const getStatus = Api.getFileTranscription as unknown as Fn
const withdraw = Api.withdrawFileTranscription as unknown as Fn
const cancelJob = Api.cancelTranscriptionJob as unknown as Fn
const getFile = Api.getFile as unknown as Fn

const toast = vi.hoisted(() => ({ add: vi.fn(), remove: vi.fn(), update: vi.fn(), clear: vi.fn() }))
mockNuxtImport('useToast', () => () => toast)

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const fn of [getOptions, transcribe, getStatus, withdraw, cancelJob, getFile, toast.add]) fn.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	useTranscribeDialog().open.value = false
})

function connection(overrides: Partial<TranscriptionConnectionItem> = {}): TranscriptionConnectionItem {
	return { id: 'c1', name: 'Whisper', model: 'small', provider: 'Avenvail Transcription', destination: { origin: 'http://whisper:8080', host: 'whisper', hosted: false }, instanceDefault: true, canTranslate: true, ...overrides }
}

function options(overrides: Partial<TranscribeOptions> = {}): TranscribeOptions {
	return { connections: [connection()], defaultConnectionId: 'c1', defaultLanguage: null, defaultTranslate: false, duration: 125, transcript: null, active: null, ...overrides }
}

async function openDialog(ids: string[]) {
	const wrapper = await mountSuspended(TranscribeDialog)
	mounted.push(wrapper)
	useTranscribeDialog().openFor(ids)
	await flushPromises()
	await vi.waitFor(() => expect(document.body.querySelector('[role="dialog"]')).not.toBeNull())
	return wrapper
}

function body() {
	return document.body
}

describe('Transcribe dialog', () => {
	it('starts with the instance default and sends the chosen settings', async () => {
		getOptions.mockResolvedValue({ data: options() })
		transcribe.mockResolvedValue({ data: { consumerId: 'k1', jobId: 'j1', joined: false } })
		await openDialog(['f1'])

		await vi.waitFor(() => expect(body().textContent).toContain('Instance default · small'))
		expect(body().textContent).toContain('The recording is 2:05 long.')
		expect(body().textContent).toContain('Recordings stay on your network')
		;(body().querySelector('[data-testid="transcribe-submit"]') as HTMLButtonElement).click()

		await vi.waitFor(() => expect(transcribe).toHaveBeenCalledWith({ path: { fileId: 'f1' }, body: { connectionId: 'c1', language: null, translate: false, overwriteEdited: false, destination: null } }))
		await vi.waitFor(() => expect(useTranscribeDialog().open.value).toBe(false))
	})

	it('names the hosted destination and sends it back as the confirmation', async () => {
		getOptions.mockResolvedValue({ data: options({ connections: [connection({ instanceDefault: false, provider: 'OpenAI', destination: { origin: 'https://api.openai.com:443', host: 'api.openai.com', hosted: true } })] }) })
		transcribe.mockResolvedValue({ data: { consumerId: 'k1', jobId: 'j1', joined: false } })
		await openDialog(['f1'])

		await vi.waitFor(() => expect(body().textContent).toContain('Recordings go to OpenAI at api.openai.com, outside this server.'))
		;(body().querySelector('[data-testid="transcribe-submit"]') as HTMLButtonElement).click()
		await vi.waitFor(() => expect(transcribe).toHaveBeenCalledWith(expect.objectContaining({ body: expect.objectContaining({ destination: 'https://api.openai.com:443' }) })))
	})

	it('asks before replacing an edited transcript', async () => {
		getOptions.mockResolvedValue({ data: options({ transcript: { revision: 3, edited: true, outdated: false, model: 'small', language: 'en' } }) })
		await openDialog(['f1'])

		await vi.waitFor(() => expect(body().querySelector('[data-testid="transcribe-edited"]')).not.toBeNull())
		expect((body().querySelector('[data-testid="transcribe-submit"]') as HTMLButtonElement).disabled).toBe(true)
	})

	it('says so when every file kept its edited transcript', async () => {
		getOptions.mockResolvedValue({ data: options() })
		transcribe.mockRejectedValue({ data: { code: 'transcript_edited' } })
		await openDialog(['f1', 'f2'])

		await vi.waitFor(() => expect(body().querySelector('[data-testid="transcribe-submit"]')).not.toBeNull())
		;(body().querySelector('[data-testid="transcribe-submit"]') as HTMLButtonElement).click()
		await vi.waitFor(() => expect(toast.add).toHaveBeenCalledWith(expect.objectContaining({
			color: 'warning',
			title: 'Nothing to transcribe',
			description: '2 files kept their edited transcripts.',
		})))
	})

	it('shows the options of the files opened last', async () => {
		let first!: (value: unknown) => void
		getOptions.mockReturnValueOnce(new Promise((resolve) => { first = resolve }))
		getOptions.mockResolvedValueOnce({ data: options({ duration: 61 }) })
		await mountSuspended(TranscribeDialog).then(w => mounted.push(w))
		useTranscribeDialog().openFor(['f1'])
		await flushPromises()
		useTranscribeDialog().openFor(['f2'])
		await flushPromises()
		first({ data: options({ duration: 3600 }) })
		await flushPromises()

		await vi.waitFor(() => expect(body().textContent).toContain('The recording is 1:01 long.'))
		expect(body().textContent).not.toContain('1:00:00')
	})

	it('explains when there is no connection to use', async () => {
		getOptions.mockResolvedValue({ data: options({ connections: [], defaultConnectionId: null }) })
		await openDialog(['f1'])

		await vi.waitFor(() => expect(body().querySelector('[data-testid="transcribe-no-connection"]')).not.toBeNull())
		expect(body().querySelector('[data-testid="transcribe-submit"]')).toBeNull()
	})
})

function audioFile(patch: Record<string, unknown> = {}) {
	return { id: 'f1', name: 'talk.mp3', mimeType: 'audio/mpeg', size: 10, revision: 1, contentUrl: '/c', thumbnailUrl: null, processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [], ...patch }
}

async function openTranscriptTab(wrapper: { find: (s: string) => { exists: () => boolean }, findAll: (s: string) => { text: () => string, trigger: (e: string, o?: object) => Promise<void> }[] }) {
	const tab = wrapper.findAll('[role="tab"]').find(t => t.text().startsWith('Transcript'))!
	await tab.trigger('mousedown', { button: 0 })
	await flushPromises()
}

describe('Transcription status in file details', () => {
	it('spins on the Transcript tab, shows progress inside it and withdraws your own request', async () => {
		getStatus.mockResolvedValue({ data: { active: { jobId: 'j1', state: 'submitted', progress: 0.42, consumerId: 'k1', canCancel: false, createdAt: '2026-12-12T00:00:00Z' }, failed: null } })
		withdraw.mockResolvedValue({ data: undefined })
		getFile.mockResolvedValue({ data: audioFile() })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		mounted.push(wrapper)
		await flushPromises()

		expect(wrapper.find('[data-testid="transcript-tab-busy"]').exists()).toBe(true)
		expect(wrapper.find('[data-testid="file-overview"]').text()).not.toContain('Transcribing')
		await openTranscriptTab(wrapper)
		expect(wrapper.find('[data-testid="transcription-active"]').text()).toContain('Transcribing, 42%')
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		await wrapper.find('[data-testid="transcription-cancel"]').trigger('click')
		await vi.waitFor(() => expect(withdraw).toHaveBeenCalledWith({ path: { fileId: 'f1', consumerId: 'k1' } }))
		expect(cancelJob).not.toHaveBeenCalled()
		await flushPromises()
		expect(wrapper.find('[data-testid="transcript-tab-busy"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="transcript-empty"]').exists()).toBe(true)
	})

	it('lets an administrator cancel a job they didn\'t ask for', async () => {
		getStatus.mockResolvedValue({ data: { active: { jobId: 'j1', state: 'queued', progress: null, consumerId: null, canCancel: true, createdAt: '2026-12-12T00:00:00Z' }, failed: null } })
		cancelJob.mockResolvedValue({ data: undefined })
		getFile.mockResolvedValue({ data: audioFile({ mimeType: 'video/mp4', name: 'talk.mp4' }) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		mounted.push(wrapper)
		await flushPromises()
		await openTranscriptTab(wrapper)

		expect(wrapper.find('[data-testid="transcription-active"]').text()).toContain('Waiting to transcribe')
		await wrapper.find('[data-testid="transcription-cancel"]').trigger('click')
		await vi.waitFor(() => expect(cancelJob).toHaveBeenCalledWith({ path: { jobId: 'j1' } }))
	})

	it('offers Transcribe in an empty Transcript tab', async () => {
		const wrapper = await mountSuspended(TranscriptTab, { props: { fileId: 'f1', transcribable: true, hasTranscript: false, transcript: null, status: { active: null, failed: null } } })
		mounted.push(wrapper)

		expect(wrapper.find('[data-testid="transcript-empty"]').text()).toContain('No transcript yet')
		expect(wrapper.find('[data-testid="transcription-failed"]').exists()).toBe(false)
		await wrapper.find('[data-testid="transcription-transcribe"]').trigger('click')
		expect(useTranscribeDialog().fileIds.value).toEqual(['f1'])
	})

	it('shows a failure and opens the dialog to try again', async () => {
		const failed = { jobId: 'j1', code: 'transcription_failed', error: 'The audio is damaged.', finishedAt: '2026-12-12T00:00:00Z' }
		const wrapper = await mountSuspended(TranscriptTab, { props: { fileId: 'f1', transcribable: true, hasTranscript: false, transcript: null, status: { active: null, failed } } })
		mounted.push(wrapper)

		expect(wrapper.find('[data-testid="transcription-failed"]').text()).toContain('Transcription failed: The audio is damaged.')
		const retry = wrapper.find('[data-testid="transcription-transcribe"]')
		expect(retry.text()).toBe('Try again')
		await retry.trigger('click')
		expect(useTranscribeDialog().fileIds.value).toEqual(['f1'])
	})

	it('shows no Transcribe button where the file can\'t be transcribed', async () => {
		const wrapper = await mountSuspended(TranscriptTab, { props: { fileId: 'f1', transcribable: false, hasTranscript: false, transcript: null, status: null } })
		mounted.push(wrapper)
		expect(wrapper.find('[data-testid="transcription-transcribe"]').exists()).toBe(false)
	})

	it('stays out of the way for files that aren\'t audio or video', async () => {
		getFile.mockResolvedValue({ data: audioFile({ name: 'cat.png', mimeType: 'image/png' }) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		mounted.push(wrapper)
		await flushPromises()

		expect(wrapper.findAll('[role="tab"]').map(t => t.text())).toEqual(['Overview', 'Properties'])
		expect(wrapper.find('[data-testid="transcript-tab"]').exists()).toBe(false)
		expect(getStatus).not.toHaveBeenCalled()
	})

	it('hides automatic transcription being off and explains other skips in the Transcript tab, never offering to run them', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		const skipped = (skipReason: string) => ({ processor: 'avenvail.transcription.transcribe', name: 'Transcription', state: 'skipped', error: null, updatedAt: '2026-12-12T00:00:00Z', skipReason, errorKind: null })
		getFile.mockResolvedValue({ data: audioFile({ processing: [skipped('disabled')] }) })
		const off = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		mounted.push(off)
		await flushPromises()
		await openTranscriptTab(off)
		expect(off.find('[data-testid="processing-skipped"]').exists()).toBe(false)

		getFile.mockResolvedValue({ data: audioFile({ id: 'f2', processing: [skipped('too_long')] }) })
		const long = await mountSuspended(FileDetail, { props: { id: 'f2' } })
		mounted.push(long)
		await flushPromises()
		expect(long.find('[data-testid="file-overview"] [data-testid="processing-skipped"]').exists()).toBe(false)
		await openTranscriptTab(long)
		const note = long.find('[data-testid="transcript-empty"] [data-testid="processing-skipped"]')
		expect(note.text()).toContain('longer than the automatic limit')
		expect(note.find('button').exists()).toBe(false)
	})
})
