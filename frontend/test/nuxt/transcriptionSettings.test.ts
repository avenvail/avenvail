import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProcessingSettings from '~/components/transcription/ProcessingSettings.vue'
import * as Api from '~/api/generated'
import type { RetranscribeSummary, TranscriptionSettings } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getSettings = Api.getTranscriptionSettings as unknown as Fn
const update = Api.updateTranscriptionSettings as unknown as Fn
const getSummary = Api.getRetranscribeSummary as unknown as Fn
const retranscribe = Api.retranscribe as unknown as Fn
const getHosting = Api.getConnectionHosting as unknown as Fn

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const fn of [getSettings, update, getSummary, retranscribe, getHosting]) fn.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
})

function settings(hosted = false, overrides: Partial<TranscriptionSettings> = {}): TranscriptionSettings {
	return {
		connection: {
			id: 'c1', name: 'Whisper', model: 'small', provider: hosted ? 'OpenAI' : 'Avenvail Transcription',
			destination: hosted ? { origin: 'https://api.openai.com:443', host: 'api.openai.com', hosted: true } : { origin: 'http://whisper:8080', host: 'whisper', hosted: false },
			worker: !hosted, canTranslate: false, automaticConfirmed: !hosted, membersConfirmed: !hosted, bulkConfirmed: !hosted, revision: 3,
		},
		language: null, translate: false, audio: true, video: true, maxDurationSeconds: 3600, allowMembers: null, membersAllowed: !hosted,
		...overrides,
	}
}

async function mount(s: TranscriptionSettings, summary: RetranscribeSummary = { files: 0, seconds: 0, editedSkipped: 0, pending: false, review: null }) {
	getSettings.mockResolvedValue({ data: s })
	getSummary.mockResolvedValue({ data: summary })
	getHosting.mockResolvedValue({ data: { destination: s.connection?.destination ?? null, provider: s.connection?.provider ?? '', uses: [] } })
	const wrapper = await mountSuspended(ProcessingSettings, { props: { processorId: 'avenvail.transcription.transcribe', connectionId: s.connection?.id ?? null } })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

describe('Transcription processing settings', () => {
	it('saves the options, in seconds, and keeps translation off when the model can\'t', async () => {
		const wrapper = await mount(settings())
		expect(wrapper.find('[data-testid="transcription-translate"] button, [data-testid="transcription-translate"]').attributes('disabled')).toBeDefined()
		expect(wrapper.text()).toContain('This connection\'s model can\'t translate.')

		expect(wrapper.find('[data-testid="transcription-settings-save"]').exists()).toBe(false)

		update.mockResolvedValue({ data: settings(false, { language: 'de' }) })
		const language = wrapper.find('[data-testid="transcription-language"] input, input[data-testid="transcription-language"]')
		await language.setValue('de')
		expect(update).not.toHaveBeenCalled()
		await language.trigger('blur')
		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ body: { language: 'de', translate: false, audio: true, video: true, maxDurationSeconds: 3600, allowMembers: true } }))
		await flushPromises()
		await language.trigger('blur')
		expect(update).toHaveBeenCalledTimes(1)
	})

	it('saves a checkbox as soon as it changes and the longest recording once it settles', async () => {
		const wrapper = await mount(settings())
		update.mockResolvedValue({ data: settings(false, { video: false }) })
		await wrapper.find('[data-testid="transcription-video"] button, button[data-testid="transcription-video"]').trigger('click')
		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ body: { language: null, translate: false, audio: true, video: false, maxDurationSeconds: 3600, allowMembers: true } }))
		await flushPromises()

		vi.useFakeTimers()
		try {
			update.mockResolvedValue({ data: settings(false, { video: false, maxDurationSeconds: 7200 }) })
			const minutes = wrapper.find('[data-testid="transcription-max-duration"] input, input[data-testid="transcription-max-duration"]')
			await minutes.setValue('90')
			await minutes.trigger('blur')
			await minutes.setValue('120')
			await minutes.trigger('blur')
			expect(update).toHaveBeenCalledTimes(1)
			await vi.advanceTimersByTimeAsync(700)
		}
		finally {
			vi.useRealTimers()
		}
		await vi.waitFor(() => expect(update).toHaveBeenLastCalledWith({ body: { language: null, translate: false, audio: true, video: false, maxDurationSeconds: 7200, allowMembers: true } }))
		expect(update).toHaveBeenCalledTimes(2)
	})

	it('saves a setting turned back while its first save was running', async () => {
		const wrapper = await mount(settings(false, { allowMembers: false }))
		let finish!: (value: unknown) => void
		update.mockReturnValueOnce(new Promise((resolve) => { finish = resolve }))
		const members = wrapper.find('[data-testid="transcription-allow-members"] button, button[data-testid="transcription-allow-members"]')
		await members.trigger('click')
		await vi.waitFor(() => expect(update).toHaveBeenCalledTimes(1))
		await members.trigger('click')
		update.mockResolvedValueOnce({ data: settings(false, { allowMembers: false }) })
		finish({ data: settings(false, { allowMembers: true }) })
		await vi.waitFor(() => expect(update).toHaveBeenCalledTimes(2))
		expect(update).toHaveBeenLastCalledWith({ body: expect.objectContaining({ allowMembers: false }) })
	})

	it('saves the language on Enter and holds retranscription until settings are saved', async () => {
		const wrapper = await mount(settings(), { files: 3, seconds: 600, editedSkipped: 0, pending: false, review: null })
		const open = () => wrapper.find('[data-testid="transcription-retranscribe-open"]')
		expect(open().attributes('disabled')).toBeUndefined()

		let finish!: (value: unknown) => void
		update.mockReturnValueOnce(new Promise((resolve) => { finish = resolve }))
		const language = wrapper.find('[data-testid="transcription-language"] input, input[data-testid="transcription-language"]')
		await language.setValue('de')
		expect(open().attributes('disabled')).toBeDefined()
		await language.trigger('keydown', { key: 'Enter' })
		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ body: expect.objectContaining({ language: 'de' }) }))
		expect(open().attributes('disabled')).toBeDefined()

		finish({ data: settings(false, { language: 'de' }) })
		await flushPromises()
		expect(open().attributes('disabled')).toBeUndefined()
	})

	it('treats a cleared longest recording as the default instead of an unsaved change', async () => {
		const wrapper = await mount(settings(), { files: 3, seconds: 600, editedSkipped: 0, pending: false, review: null })
		const minutes = wrapper.find('[data-testid="transcription-max-duration"] input, input[data-testid="transcription-max-duration"]')
		await minutes.setValue('')
		await minutes.trigger('blur')
		await new Promise(resolve => setTimeout(resolve, 700))
		await flushPromises()

		expect(update).not.toHaveBeenCalled()
		expect(wrapper.find('[data-testid="transcription-retranscribe-open"]').attributes('disabled')).toBeUndefined()
	})

	it('shows the settings even when the retranscription count fails, and saves without reporting that count', async () => {
		getSummary.mockRejectedValue(new Error('down'))
		getSettings.mockResolvedValue({ data: settings() })
		getHosting.mockResolvedValue({ data: { destination: null, provider: '', uses: [] } })
		const wrapper = await mountSuspended(ProcessingSettings, { props: { processorId: 'avenvail.transcription.transcribe', connectionId: 'c1' } })
		mounted.push(wrapper)
		await flushPromises()
		expect(wrapper.find('[data-testid="transcription-language"]').exists()).toBe(true)

		update.mockResolvedValue({ data: settings(false, { video: false }) })
		await wrapper.find('[data-testid="transcription-video"] button, button[data-testid="transcription-video"]').trigger('click')
		await vi.waitFor(() => expect(update).toHaveBeenCalled())
		await flushPromises()
		expect(wrapper.emitted('changed')).toHaveLength(1)
	})

	it('shows the settings of the connection chosen last', async () => {
		let first!: (value: unknown) => void
		getSettings.mockReturnValueOnce(new Promise((resolve) => { first = resolve }))
		getSettings.mockResolvedValueOnce({ data: settings(false, { language: 'fr' }) })
		getSummary.mockResolvedValue({ data: { files: 0, seconds: 0, editedSkipped: 0, pending: false, review: null } })
		getHosting.mockResolvedValue({ data: { destination: null, provider: '', uses: [] } })
		const wrapper = await mountSuspended(ProcessingSettings, { props: { processorId: 'avenvail.transcription.transcribe', connectionId: 'c1' } })
		mounted.push(wrapper)
		await wrapper.setProps({ connectionId: 'c2' })
		await flushPromises()
		first({ data: settings(false, { language: 'de' }) })
		await flushPromises()

		expect((wrapper.find('[data-testid="transcription-language"] input, input[data-testid="transcription-language"]').element as HTMLInputElement).value).toBe('fr')
	})

	it('offers retranscription with counts and confirms sending hours of audio to a hosted service', async () => {
		const wrapper = await mount(settings(true), { files: 312, seconds: 86 * 3600, editedSkipped: 14, pending: false, review: 'r1' })
		const box = wrapper.find('[data-testid="transcription-retranscribe"]')
		expect(box.text()).toContain('312 files use a different transcription setup (86 hours of audio and video)')
		expect(box.text()).toContain('14 edited transcripts will be skipped')

		retranscribe.mockResolvedValue({ data: { files: 312, seconds: 86 * 3600, editedSkipped: 14, pending: true } })
		await wrapper.find('[data-testid="transcription-retranscribe-open"]').trigger('click')
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-retranscribe-hosted"]')?.textContent).toContain('This sends 86 hours of audio and video to api.openai.com.'))
		;(document.body.querySelector('[data-testid="transcription-retranscribe-confirm"]') as HTMLButtonElement).click()
		await vi.waitFor(() => expect(retranscribe).toHaveBeenCalledWith({ body: { destination: 'https://api.openai.com:443', connectionId: 'c1', revision: 3, review: 'r1' } }))
	})

	it('asks to confirm a hosted service before automatic use', async () => {
		const wrapper = await mount(settings(true))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="hosted-disclosure-confirm"]').exists()).toBe(true))
		expect(wrapper.text()).toContain('Allow sending to api.openai.com')
	})

	it('refreshes the count and asks again when the files or settings changed since the review', async () => {
		const wrapper = await mount(settings(), { files: 1, seconds: 12, editedSkipped: 0, pending: false, review: 'r1' })
		retranscribe.mockRejectedValue({ status: 409, data: { code: 'transcription_review_changed' } })
		getSummary.mockResolvedValue({ data: { files: 2, seconds: 24, editedSkipped: 0, pending: false, review: 'r2' } })
		await wrapper.find('[data-testid="transcription-retranscribe-open"]').trigger('click')
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-retranscribe-confirm"]')).not.toBeNull())
		;(document.body.querySelector('[data-testid="transcription-retranscribe-confirm"]') as HTMLButtonElement).click()
		await vi.waitFor(() => expect(wrapper.find('[data-testid="transcription-retranscribe"]').text()).toContain('2 files use a different transcription setup'))
		expect(retranscribe).toHaveBeenCalledWith({ body: expect.objectContaining({ review: 'r1' }) })
	})

	it('keeps checking a running retranscription until it finishes', async () => {
		vi.useFakeTimers({ shouldAdvanceTime: true })
		try {
			const wrapper = await mount(settings(), { files: 3, seconds: 600, editedSkipped: 0, pending: true, review: 'r1' })
			expect(wrapper.text()).toContain('Transcribing files again')
			getSummary.mockResolvedValue({ data: { files: 0, seconds: 0, editedSkipped: 0, pending: false, review: 'r2' } })
			await vi.advanceTimersByTimeAsync(6000)
			await flushPromises()
			expect(wrapper.find('[data-testid="transcription-retranscribe"]').exists()).toBe(false)
			const calls = getSummary.mock.calls.length
			await vi.advanceTimersByTimeAsync(20000)
			expect(getSummary.mock.calls.length).toBe(calls)
		}
		finally {
			vi.useRealTimers()
		}
	})
})
