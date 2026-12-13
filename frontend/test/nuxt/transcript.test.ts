import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SharingShareDialog, TranscriptionTranscript, TranscriptionTranscriptTab } from '#components'
import * as Api from '~/api/generated'
import type { TranscriptItem, TranscriptSegment } from '~/api/generated'
import { touchesTranscript } from '~/composables/useFileTranscript'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const editSegment = Api.editTranscriptSegment as unknown as Fn
const editText = Api.editTranscriptText as unknown as Fn
const deleteTranscript = Api.deleteTranscript as unknown as Fn
const shareFile = Api.shareFile as unknown as Fn
const updateShare = Api.updateShare as unknown as Fn

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const fn of [editSegment, editText, deleteTranscript, shareFile, updateShare]) fn.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	document.body.innerHTML = ''
})

function segment(id: number, start: number, end: number, text: string): TranscriptSegment {
	return { id, start, end, text, speaker: null, confidence: null, words: null, edited: false }
}

const segments = [segment(0, 0, 2.5, 'Hello team.'), segment(1, 3, 5.5, 'The budget review is on Friday.'), segment(2, 6, 9, 'Bring the BUDGET numbers.')]

function transcript(overrides: Partial<TranscriptItem> = {}, list = segments): TranscriptItem {
	return {
		revision: 4, state: 'current', edited: false, engine: 'whisper.cpp', model: 'small', language: 'de', outputLanguage: 'en', duration: 10, hasTimings: list.length > 0,
		translate: true, createdAt: '2026-12-12T10:00:00Z', updatedAt: '2026-12-12T10:00:00Z',
		document: {
			schema: 1, engine: 'whisper.cpp', model: 'small', connection: 'Office worker', sourceBlobId: null, createdAt: '2026-12-12T10:00:00Z', language: 'de', languageProbability: null,
			outputLanguage: 'en', duration: 10, confidence: null, text: list.length ? list.map(s => s.text).join(' ') : 'Plain words about the roadmap.', segments: list,
		},
		...overrides,
	}
}

async function mount(item: TranscriptItem, media: HTMLMediaElement | null = null, extra: Record<string, unknown> = {}) {
	const wrapper = await mountSuspended(TranscriptionTranscript, { props: { fileId: 'f1', transcript: item, media, ...extra }, attachTo: document.body })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

async function openMenu(wrapper: { find: (s: string) => { trigger: (e: string, o?: object) => Promise<void> } }) {
	await wrapper.find('[data-testid="transcript-actions"]').trigger('keydown', { key: 'Enter' })
	await vi.waitFor(() => expect(document.body.querySelector('[role="menu"]')).not.toBeNull())
}

const menuItems = () => [...document.body.querySelectorAll<HTMLElement>('[role="menuitem"]')]
const menuItem = (label: string) => menuItems().find(i => i.textContent?.trim() === label)

describe('transcript helpers', () => {
	it('finds the segment playing at a time, including a short pause after it', () => {
		expect(activeSegmentId(segments, 0)).toBe(0)
		expect(activeSegmentId(segments, 2.7)).toBe(0)
		expect(activeSegmentId(segments, 4)).toBe(1)
		expect(activeSegmentId(segments, 9.5)).toBeNull()
		expect(activeSegmentId([segment(0, 1, 2, 'Late start.')], 0.5)).toBeNull()
		expect(activeSegmentId([], 3)).toBeNull()
	})

	it('matches and highlights text without HTML, ignoring case', () => {
		expect(matchingSegments(segments, ' budget ')).toEqual([1, 2])
		expect(matchingSegments(segments, '')).toEqual([])
		expect(highlightParts('Bring the BUDGET numbers, budget!', 'budget')).toEqual([
			{ text: 'Bring the ', match: false }, { text: 'BUDGET', match: true }, { text: ' numbers, ', match: false }, { text: 'budget', match: true }, { text: '!', match: false },
		])
		expect(highlightParts('<b>x</b>', 'x')).toEqual([{ text: '<b>', match: false }, { text: 'x', match: true }, { text: '</b>', match: false }])
	})

	it('formats timestamps with hours only past an hour', () => {
		expect(formatTimestamp(3.9)).toBe('0:03')
		expect(formatTimestamp(3725)).toBe('1:02:05')
	})
})

describe('Transcript', () => {
	it('keeps the languages, model and connection in Transcript information, and seeks the player from a segment', async () => {
		const audio = document.createElement('audio')
		const wrapper = await mount(transcript(), audio)
		expect(wrapper.text()).not.toContain('Office worker')
		expect(wrapper.find('h3').exists()).toBe(false)
		expect(wrapper.findAll('[data-testid="transcript-segments"] li')).toHaveLength(3)

		await openMenu(wrapper)
		menuItem('Transcript information')!.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcript-details"]')).not.toBeNull())
		const details = document.body.querySelector('[data-testid="transcript-details"]')!.textContent!
		for (const value of ['German to English', 'small', 'whisper.cpp', 'Office worker', '0:10']) expect(details).toContain(value)
		expect(document.body.querySelector('[data-testid="transcript-edited"]')).toBeNull()

		await wrapper.findAll('[data-testid="transcript-seek"]')[1]!.trigger('click')
		expect(audio.currentTime).toBe(3)
		await flushPromises()
		expect(wrapper.find('[aria-current="true"]').text()).toContain('The budget review is on Friday.')
	})

	it('counts and steps through matches', async () => {
		const wrapper = await mount(transcript())
		const find = () => wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]')
		await find().setValue('budget')
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('1 of 2')
		await find().trigger('keydown', { key: 'Enter' })
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('2 of 2')
		expect(wrapper.findAll('mark').map(m => m.text())).toEqual(['budget', 'BUDGET'])
		await find().setValue('nothing like it')
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('No matches')
	})

	it('keeps the match position within the matches left after the transcript changes', async () => {
		const wrapper = await mount(transcript())
		const find = () => wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]')
		await find().setValue('budget')
		await find().trigger('keydown', { key: 'Enter' })
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('2 of 2')

		await wrapper.setProps({ transcript: transcript({ revision: 5 }, [segments[0]!, segments[1]!, { ...segments[2]!, text: 'Bring the numbers.' }]) })
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('1 of 1')
	})

	it('saves a correction with the revision it was made on', async () => {
		const corrected = transcript({ revision: 5, edited: true }, [segments[0]!, { ...segments[1]!, text: 'Moved to Monday.', edited: true }, segments[2]!])
		editSegment.mockResolvedValue({ data: corrected })
		const wrapper = await mount(transcript())

		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[1]!.trigger('click')
		await wrapper.find('[data-testid="transcript-segment-input"] textarea, textarea[data-testid="transcript-segment-input"]').setValue('Moved to Monday.')
		await wrapper.find('[data-testid="transcript-segment-save"]').trigger('submit')
		await vi.waitFor(() => expect(editSegment).toHaveBeenCalledWith({ path: { fileId: 'f1', segmentId: 1 }, body: { revision: 4, text: 'Moved to Monday.' } }))
		await flushPromises()
		expect(wrapper.text()).toContain('Moved to Monday.')
		await openMenu(wrapper)
		menuItem('Transcript information')!.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcript-edited"]')).not.toBeNull())
		expect(wrapper.emitted('changed')![0]).toEqual([corrected])
	})

	it('reloads when someone else changed the transcript first', async () => {
		editSegment.mockRejectedValue({ data: { code: 'transcript_changed', title: 'Conflict', status: 409 } })
		const wrapper = await mount(transcript())

		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[0]!.trigger('click')
		await wrapper.find('[data-testid="transcript-segment-save"]').trigger('submit')
		await flushPromises()
		expect(wrapper.emitted('changed')).toEqual([[null]])
		expect(wrapper.find('[data-testid="transcript-segment-input"]').exists()).toBe(false)
	})

	it('shows a transcript without timings as text that is corrected as a whole', async () => {
		editText.mockResolvedValue({ data: transcript({ revision: 5 }, []) })
		const wrapper = await mount(transcript({}, []))
		expect(wrapper.find('[data-testid="transcript-segments"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="transcript-text"]').text()).toBe('Plain words about the roadmap.')
		expect(wrapper.text()).toContain('No timings')
		expect(wrapper.find('[data-testid="transcript-find"]').exists()).toBe(false)
	})

	it('stops correcting the whole text on Escape', async () => {
		const wrapper = await mount(transcript({}, []))
		await openMenu(wrapper)
		menuItem('Correct text')!.click()
		await vi.waitFor(() => expect(wrapper.find('[data-testid="transcript-text-input"]').exists()).toBe(true))

		await wrapper.find('[data-testid="transcript-text-input"] textarea, textarea[data-testid="transcript-text-input"]').trigger('keydown', { key: 'Escape' })
		expect(wrapper.find('[data-testid="transcript-text-input"]').exists()).toBe(false)
		expect(editText).not.toHaveBeenCalled()
	})

	it('offers retranscribing or discarding an outdated transcript, and no corrections', async () => {
		deleteTranscript.mockResolvedValue({ data: undefined })
		const wrapper = await mount(transcript({ state: 'outdated', edited: true }))
		expect(wrapper.find('[data-testid="transcript-outdated"]').text()).toContain('The file changed after this transcript was edited')
		expect(wrapper.find('[data-testid="transcript-segment-edit"]').exists()).toBe(false)

		const discard = wrapper.findAll('[data-testid="transcript-outdated"] button').find(b => b.text() === 'Discard')!
		await discard.trigger('click')
		await vi.waitFor(() => expect(document.body.querySelector('[role="alertdialog"], [role="dialog"]')).not.toBeNull())
		const confirm = [...document.body.querySelectorAll<HTMLButtonElement>('[role="alertdialog"] button, [role="dialog"] button')].find(b => b.textContent?.trim() === 'Discard')!
		confirm.click()
		await vi.waitFor(() => expect(deleteTranscript).toHaveBeenCalledWith({ path: { fileId: 'f1' }, query: { revision: 4 } }))
		await flushPromises()
		expect(wrapper.emitted('changed')).toEqual([[null]])
	})

	it('saves against the revision the correction started from, even after a live reload', async () => {
		editSegment.mockRejectedValue({ data: { code: 'transcript_changed', title: 'Conflict', status: 409 } })
		const wrapper = await mount(transcript())
		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[1]!.trigger('click')
		await wrapper.find('[data-testid="transcript-segment-input"] textarea, textarea[data-testid="transcript-segment-input"]').setValue('Moved to Monday.')

		await wrapper.setProps({ transcript: transcript({ revision: 9 }) })
		await wrapper.find('[data-testid="transcript-segment-save"]').trigger('submit')

		await vi.waitFor(() => expect(editSegment).toHaveBeenCalledWith({ path: { fileId: 'f1', segmentId: 1 }, body: { revision: 4, text: 'Moved to Monday.' } }))
		await flushPromises()
		expect(wrapper.emitted('changed')).toEqual([[null]])
	})

	it('starts no other correction while one is saving', async () => {
		let finish!: (value: unknown) => void
		editSegment.mockReturnValue(new Promise((resolve) => { finish = resolve }))
		const wrapper = await mount(transcript())
		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[0]!.trigger('click')
		await wrapper.find('[data-testid="transcript-segment-save"]').trigger('submit')
		await flushPromises()

		const input = wrapper.find('[data-testid="transcript-segment-input"] textarea, textarea[data-testid="transcript-segment-input"]')
		expect(input.attributes('readonly')).toBeDefined()
		const others = wrapper.findAll('[data-testid="transcript-segment-edit"]')
		expect(others.length).toBe(2)
		expect(others.every(b => b.attributes('disabled') !== undefined)).toBe(true)
		await others[0]!.trigger('click')
		expect(wrapper.findAll('[data-testid="transcript-segment-input"]')).toHaveLength(1)

		finish({ data: transcript({ revision: 5, edited: true }) })
		await flushPromises()
		expect(wrapper.find('[data-testid="transcript-segment-input"]').exists()).toBe(false)
		expect(wrapper.findAll('[data-testid="transcript-segment-edit"]').every(b => b.attributes('disabled') === undefined)).toBe(true)
		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[0]!.trigger('click')
		expect(wrapper.find('[data-testid="transcript-segment-input"] textarea, textarea[data-testid="transcript-segment-input"]').attributes('readonly')).toBeUndefined()
	})

	it('ignores a save that finishes after the panel moved to another file', async () => {
		let finish!: (value: unknown) => void
		editSegment.mockReturnValue(new Promise((resolve) => { finish = resolve }))
		const wrapper = await mount(transcript())
		await wrapper.findAll('[data-testid="transcript-segment-edit"]')[0]!.trigger('click')
		await wrapper.find('[data-testid="transcript-segment-save"]').trigger('submit')
		await flushPromises()

		await wrapper.setProps({ fileId: 'f2', transcript: transcript({ revision: 1 }) })
		finish({ data: transcript({ revision: 5, edited: true }) })
		await flushPromises()
		expect(editSegment).toHaveBeenCalledWith(expect.objectContaining({ path: { fileId: 'f1', segmentId: 0 } }))
		expect(wrapper.emitted('changed')).toBeUndefined()
		expect(wrapper.find('[data-testid="transcript-edited"]').exists()).toBe(false)
	})

	it('shows match navigation only while searching', async () => {
		const wrapper = await mount(transcript())
		expect(wrapper.find('[data-testid="transcript-matches"]').exists()).toBe(false)
		expect(wrapper.find('button[aria-label="Next match"]').exists()).toBe(false)
		const find = wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]')
		await find.setValue('budget')
		expect(wrapper.find('button[aria-label="Next match"]').exists()).toBe(true)
		await find.trigger('keydown', { key: 'Escape' })
		expect(wrapper.find('[data-testid="transcript-matches"]').exists()).toBe(false)
	})

	it('toggles following playback with a pressed icon button', async () => {
		const audio = document.createElement('audio')
		const wrapper = await mount(transcript(), audio)
		const toggle = () => wrapper.find('[data-testid="transcript-follow"]')
		expect(toggle().attributes('aria-pressed')).toBe('true')
		expect(toggle().attributes('aria-label')).toBe('Follow playback')
		await toggle().trigger('click')
		expect(toggle().attributes('aria-pressed')).toBe('false')

		const silent = await mount(transcript())
		expect(silent.find('[data-testid="transcript-follow"]').exists()).toBe(false)
	})

	it('groups copying, downloads and transcribing again in the menu', async () => {
		const wrapper = await mount(transcript(), null, { canRetranscribe: true, segmentsUrl: '/api/v1/files/f1/attachments/a2/content' })
		await openMenu(wrapper)
		expect(menuItems().map(i => i.textContent?.trim())).toEqual([
			'Copy transcript', 'Transcript information',
			'Download text (TXT)', 'Download subtitles (SRT)', 'Download subtitles (WebVTT)', 'Download segments (JSON)',
			'Transcribe again', 'Discard',
		])
		expect(menuItem('Download segments (JSON)')!.closest('a')?.getAttribute('href') ?? menuItem('Download segments (JSON)')!.getAttribute('href')).toBe('/api/v1/files/f1/attachments/a2/content?download=1')
		menuItem('Transcribe again')!.click()
		expect(useTranscribeDialog().fileIds.value).toEqual(['f1'])
		useTranscribeDialog().open.value = false
	})

	it('leaves out formats and actions that aren\'t available', async () => {
		const wrapper = await mount(transcript({}, []))
		await openMenu(wrapper)
		expect(menuItems().map(i => i.textContent?.trim())).toEqual(['Copy transcript', 'Transcript information', 'Correct text', 'Download text (TXT)', 'Discard'])
	})

	it('restores where the list was scrolled when it comes back into view', async () => {
		const wrapper = await mount(transcript())
		const list = wrapper.find('[data-testid="transcript-segments"]').element as HTMLElement
		list.scrollTop = 120
		await wrapper.find('[data-testid="transcript-segments"]').trigger('scroll')
		await wrapper.setProps({ visible: false })
		list.scrollTop = 0
		await wrapper.setProps({ visible: true })
		await flushPromises()
		expect(list.scrollTop).toBe(120)
	})

	it('keeps the reader\'s place on return unless playback moved on while hidden', async () => {
		const audio = document.createElement('audio')
		Object.defineProperty(audio, 'currentTime', { value: 0, writable: true })
		const wrapper = await mount(transcript(), audio)
		const list = wrapper.find('[data-testid="transcript-segments"]')
		const box = list.element as HTMLElement
		box.scrollTop = 120
		await list.trigger('scroll')
		await wrapper.setProps({ visible: false })
		await wrapper.setProps({ visible: true })
		await flushPromises()
		expect(box.scrollTop).toBe(120)

		await wrapper.setProps({ visible: false })
		audio.currentTime = 4
		audio.dispatchEvent(new Event('timeupdate'))
		await wrapper.setProps({ visible: true })
		await flushPromises()
		expect(box.scrollTop).toBe(0)
	})

	it('keeps line actions in the tab order when there is no player', async () => {
		const wrapper = await mount(transcript())
		expect(wrapper.find('[data-testid="transcript-seek"]').attributes('disabled')).toBeDefined()
		const actions = wrapper.findAll('[data-testid="transcript-segment-actions"]')
		expect(actions).toHaveLength(3)
		for (const a of actions) expect(a.classes()).not.toContain('invisible')
		const copy = actions[1]!.find('button[aria-label="Copy this line"]')
		const edit = actions[1]!.find('[data-testid="transcript-segment-edit"]')
		for (const b of [copy, edit]) {
			expect(b.attributes('disabled')).toBeUndefined()
			expect(b.attributes('tabindex')).not.toBe('-1')
			;(b.element as HTMLElement).focus()
			expect(document.activeElement).toBe(b.element)
		}
	})

	it('offers the subtitle downloads for an outdated transcript too', async () => {
		const wrapper = await mount(transcript({ state: 'outdated', edited: true }))
		await wrapper.find('[data-testid="transcript-actions"]').trigger('click')
		await vi.waitFor(() => expect(document.body.textContent).toContain('WebVTT'))
	})
})

describe('useFileTranscript', () => {
	it('reloads only for changes that can touch the transcript', () => {
		expect(touchesTranscript({ fileIds: ['f1'], reasons: ['transcript'] }, 'f1')).toBe(true)
		expect(touchesTranscript({ fileIds: ['f1'] }, 'f1')).toBe(true)
		expect(touchesTranscript({ fileIds: ['f1'], reasons: ['tagged', 'fields'] }, 'f1')).toBe(false)
		expect(touchesTranscript({ fileIds: ['f2'], reasons: ['transcript'] }, 'f1')).toBe(false)
		expect(touchesTranscript({ reasons: ['transcript'] }, 'f1')).toBe(true)
	})

	it('drops the previous file\'s transcript as soon as the file changes', async () => {
		const getTranscript = Api.getTranscript as unknown as Fn
		getTranscript.mockResolvedValueOnce({ data: transcript() })
		const id = ref('f1')
		let state!: ReturnType<typeof useFileTranscript>
		await mountSuspended(defineComponent({
			setup() {
				state = useFileTranscript(() => id.value)
				return () => h('div')
			},
		}))
		await flushPromises()
		expect(state.transcript.value?.revision).toBe(4)

		getTranscript.mockReturnValue(new Promise(() => {}))
		id.value = 'f2'
		expect(state.transcript.value).toBeNull()
		expect(state.captions.value).toBeNull()
	})
})

describe('useFileTranscript loading', () => {
	it('reports a failed load and recovers on retry', async () => {
		const getTranscript = Api.getTranscript as unknown as Fn
		getTranscript.mockRejectedValueOnce({ data: { title: 'Server error', status: 500 } })
		let state!: ReturnType<typeof useFileTranscript>
		await mountSuspended(defineComponent({
			setup() {
				state = useFileTranscript(() => 'f1')
				return () => h('div')
			},
		}))
		await flushPromises()
		expect(state.transcript.value).toBeNull()
		expect(state.loading.value).toBe(false)
		expect(state.error.value).toBeTruthy()

		getTranscript.mockResolvedValueOnce({ data: transcript() })
		await state.load()
		expect(state.error.value).toBeNull()
		expect(state.transcript.value?.revision).toBe(4)
	})
})

describe('switching files while loading', () => {
	it('drops an error from the previous file\'s transcript load', async () => {
		const getTranscript = Api.getTranscript as unknown as Fn
		let reject!: (reason: unknown) => void
		getTranscript.mockReturnValueOnce(new Promise((_, no) => { reject = no }))
		const id = ref('f1')
		let state!: ReturnType<typeof useFileTranscript>
		await mountSuspended(defineComponent({
			setup() {
				state = useFileTranscript(() => id.value)
				return () => h('div')
			},
		}))

		getTranscript.mockReturnValue(new Promise(() => {}))
		reject({ data: { title: 'Server error', status: 500 } })
		id.value = 'f2'
		await flushPromises()

		expect(state.error.value).toBeNull()
		expect(state.loading.value).toBe(true)
	})

	it('stops showing a cancel in progress for the previous file', async () => {
		const getStatus = Api.getFileTranscription as unknown as Fn
		const withdraw = Api.withdrawFileTranscription as unknown as Fn
		getStatus.mockResolvedValueOnce({ data: { active: { jobId: 'j1', consumerId: 'c1', state: 'transcribing', progress: 0.5 }, failed: null } })
		withdraw.mockReturnValueOnce(new Promise(() => {}))
		const id = ref('f1')
		let state!: ReturnType<typeof useFileTranscriptionStatus>
		await mountSuspended(defineComponent({
			setup() {
				state = useFileTranscriptionStatus(() => id.value, () => true)
				return () => h('div')
			},
		}))
		await flushPromises()
		void state.cancel()
		expect(state.cancelling.value).toBe(true)

		getStatus.mockReturnValue(new Promise(() => {}))
		id.value = 'f2'

		expect(state.cancelling.value).toBe(false)
		expect(state.status.value).toBeNull()
	})
})

describe('Transcript tab loading', () => {
	it('shows the load error with a retry instead of spinning forever', async () => {
		const wrapper = await mountSuspended(TranscriptionTranscriptTab, { props: { fileId: 'f1', transcribable: true, hasTranscript: true, transcript: null, status: null, loading: false, loadError: 'Server error' } })
		mounted.push(wrapper)
		expect(wrapper.find('[data-testid="transcript-loading"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="transcript-load-error"]').text()).toContain('Couldn\'t load the transcript')
		expect(wrapper.find('[data-testid="transcript-load-error"]').text()).toContain('Server error')
		await wrapper.find('[data-testid="transcript-load-retry"]').trigger('click')
		expect(wrapper.emitted('retry')).toHaveLength(1)

		await wrapper.setProps({ loading: true })
		expect(wrapper.find('[data-testid="transcript-loading"]').exists()).toBe(true)
	})
})

describe('Include captions on share links', () => {
	it('is offered for an audio or video file, off by default, and sent when chosen', async () => {
		shareFile.mockResolvedValue({ data: { id: 's1', url: 'https://example.test/s/x', expiresAt: null, hasPassword: false, maxDownloads: null, includeCaptions: true } })
		const wrapper = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'meeting.m4a', mimeType: 'audio/mp4' } }, attachTo: document.body })
		mounted.push(wrapper)
		const box = document.body.querySelector<HTMLButtonElement>('[data-testid="share-include-captions"] button, button[data-testid="share-include-captions"]')!
		expect(box.getAttribute('aria-checked')).toBe('false')
		box.click()
		await flushPromises()
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(shareFile).toHaveBeenCalled())
		expect((shareFile.mock.calls[0]![0] as { body: { includeCaptions: boolean } }).body.includeCaptions).toBe(true)
	})

	it('is not offered for an image, and only a change is sent from settings', async () => {
		const image = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'cat.png', mimeType: 'image/png' } }, attachTo: document.body })
		mounted.push(image)
		expect(document.body.querySelector('[data-testid="share-include-captions"]')).toBeNull()
		image.unmount()
		mounted.pop()
		document.body.innerHTML = ''

		updateShare.mockResolvedValue({ data: {} })
		const share = { id: 's2', url: 'https://example.test/s/y', expiresAt: null, hasPassword: false, maxDownloads: null, name: null, includeCaptions: true } as Share
		const settings = await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'meeting.mp4', mimeType: 'video/mp4' }, share }, attachTo: document.body })
		mounted.push(settings)
		await vi.waitFor(() => expect(document.body.querySelector('form#share-form')).not.toBeNull())
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(updateShare).toHaveBeenCalled())
		expect((updateShare.mock.calls[0]![0] as { body: Record<string, unknown> }).body).not.toHaveProperty('includeCaptions')

		updateShare.mockClear()
		settings.unmount()
		mounted.pop()
		document.body.innerHTML = ''
		mounted.push(await mountSuspended(SharingShareDialog, { props: { open: true, target: { kind: 'file', id: 'f1', name: 'meeting.mp4', mimeType: 'video/mp4' }, share }, attachTo: document.body }))
		await vi.waitFor(() => expect(document.body.querySelector('form#share-form')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="share-include-captions"] button, button[data-testid="share-include-captions"]')!.click()
		await flushPromises()
		document.body.querySelector<HTMLFormElement>('form#share-form')!.requestSubmit()
		await vi.waitFor(() => expect(updateShare).toHaveBeenCalled())
		expect((updateShare.mock.calls[0]![0] as { body: Record<string, unknown> }).body.includeCaptions).toBe(false)
	})
})
