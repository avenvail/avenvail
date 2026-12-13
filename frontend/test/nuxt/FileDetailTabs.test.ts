import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import FileDetail from '~/components/FileDetail.vue'
import * as Api from '~/api/generated'
import type { TranscriptItem } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getFile = Api.getFile as unknown as Fn
const getTranscript = Api.getTranscript as unknown as Fn
const getStatus = Api.getFileTranscription as unknown as Fn
const listFolders = Api.listFolders as unknown as Fn

const mounted: VueWrapper[] = []

afterEach(() => {
	for (const fn of [getFile, getTranscript, getStatus, listFolders]) fn.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	document.body.innerHTML = ''
})

function attachment(id: string, source: string, kind = 'text', name = id) {
	return { id, name, kind, size: 10, contentUrl: `/api/v1/files/f1/attachments/${id}/content`, createdAt: '2026-12-12T00:00:00Z', provenance: { source, tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at: '2026-12-12T00:00:00Z' } }
}

const transcriptAttachments = [attachment('t1', 'transcript', 'text', 'Transcript'), attachment('t2', 'transcript', 'json', 'Transcript segments')]

function file(patch: Record<string, unknown> = {}) {
	return {
		id: 'f1', name: 'meeting.mp4', originalName: 'meeting.mp4', mimeType: 'video/mp4', size: 10, revision: 1, contentUrl: '/api/v1/files/f1/content', thumbnailUrl: null,
		width: 720, height: 1280, takenAt: null, createdAt: '2026-12-12T00:00:00Z', folderId: null,
		processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [], createdBy: null, media: null, ...patch,
	}
}

function transcript(): TranscriptItem {
	const segments = [0, 1, 2].map(id => ({ id, start: id * 3, end: id * 3 + 2, text: `Line ${id} about the budget.`, speaker: null, confidence: null, words: null, edited: false }))
	return {
		revision: 1, state: 'current', edited: false, engine: 'whisper.cpp', model: 'small', language: 'en', outputLanguage: 'en', duration: 9, hasTimings: true, translate: false,
		createdAt: '2026-12-12T00:00:00Z', updatedAt: '2026-12-12T00:00:00Z',
		document: { schema: 1, engine: 'whisper.cpp', model: 'small', connection: 'Worker', sourceBlobId: null, createdAt: '2026-12-12T00:00:00Z', language: 'en', languageProbability: null, outputLanguage: 'en', duration: 9, confidence: null, text: '', segments },
	}
}

async function mount(id = 'f1') {
	const wrapper = await mountSuspended(FileDetail, { props: { id }, attachTo: document.body })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

const tabs = (w: VueWrapper) => w.findAll('[role="tab"]')
async function select(w: VueWrapper, label: string) {
	await tabs(w).find(t => t.text().startsWith(label))!.trigger('mousedown', { button: 0 })
	await flushPromises()
}
const selected = (w: VueWrapper) => tabs(w).find(t => t.attributes('aria-selected') === 'true')?.text()

describe('FileDetail tabs', () => {
	it('shows Overview, Properties and Transcript for audio and video, starting on Overview', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getFile.mockResolvedValue({ data: file() })
		const wrapper = await mount()
		expect(tabs(wrapper).map(t => t.text())).toEqual(['Overview', 'Properties', 'Transcript'])
		expect(selected(wrapper)).toBe('Overview')
		expect(wrapper.find('[data-testid="file-download"]').exists()).toBe(true)
		expect(wrapper.find('[data-testid="transcript-tab"]').isVisible()).toBe(false)
	})

	it('leaves the Transcript tab out for files that can\'t be transcribed', async () => {
		getFile.mockResolvedValue({ data: file({ name: 'cat.png', mimeType: 'image/png' }) })
		const wrapper = await mount()
		expect(tabs(wrapper).map(t => t.text())).toEqual(['Overview', 'Properties'])
		expect(selected(wrapper)).toBe('Overview')
		expect(wrapper.find('[data-testid="file-overview"]').isVisible()).toBe(true)
		expect(getStatus).not.toHaveBeenCalled()
	})

	it('shows the tabs for any file that already has a transcript', async () => {
		getTranscript.mockResolvedValue({ data: transcript() })
		getFile.mockResolvedValue({ data: file({ name: 'notes.bin', mimeType: 'application/octet-stream', attachments: transcriptAttachments }) })
		const wrapper = await mount()
		expect(tabs(wrapper).map(t => t.text())).toEqual(['Overview', 'Properties', 'Transcript'])
		expect(getStatus).not.toHaveBeenCalled()
	})

	it('switches tabs without touching the player, and keeps the transcript\'s search', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getTranscript.mockResolvedValue({ data: transcript() })
		getFile.mockResolvedValue({ data: file({ attachments: transcriptAttachments }) })
		const wrapper = await mount()
		const video = wrapper.find('video').element as HTMLVideoElement
		const pause = vi.spyOn(video, 'pause')

		await select(wrapper, 'Transcript')
		expect(selected(wrapper)).toBe('Transcript')
		const input = wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]')
		await input.setValue('budget')
		await select(wrapper, 'Overview')
		expect(wrapper.find('[data-testid="transcript-tab"]').isVisible()).toBe(false)
		await select(wrapper, 'Properties')
		expect(wrapper.find('[data-testid="file-properties"]').isVisible()).toBe(true)
		await select(wrapper, 'Transcript')

		expect(wrapper.find('video').element).toBe(video)
		expect(pause).not.toHaveBeenCalled()
		expect((wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]').element as HTMLInputElement).value).toBe('budget')
		expect(wrapper.find('[data-testid="transcript-matches"]').text()).toBe('1 of 3')
	})

	it('goes back to Overview and drops the transcript\'s state for another file', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getTranscript.mockResolvedValue({ data: transcript() })
		getFile.mockResolvedValue({ data: file({ attachments: transcriptAttachments }) })
		const wrapper = await mount()
		await select(wrapper, 'Transcript')
		await wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]').setValue('budget')

		getFile.mockResolvedValue({ data: file({ id: 'f2', name: 'other.mp4', attachments: transcriptAttachments.map(a => ({ ...a, contentUrl: a.contentUrl.replace('f1', 'f2') })) }) })
		await wrapper.setProps({ id: 'f2' })
		await flushPromises()
		expect(selected(wrapper)).toBe('Overview')
		await select(wrapper, 'Transcript')
		expect((wrapper.find('[data-testid="transcript-find"] input, input[data-testid="transcript-find"]').element as HTMLInputElement).value).toBe('')
	})

	it('moves between tabs with the arrow keys', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getFile.mockResolvedValue({ data: file() })
		const wrapper = await mount()
		const overview = tabs(wrapper)[0]!
		;(overview.element as HTMLElement).focus()
		await overview.trigger('keydown', { key: 'ArrowRight' })
		await flushPromises()
		expect(document.activeElement).toBe(tabs(wrapper)[1]!.element)
		expect(selected(wrapper)).toBe('Properties')
		await tabs(wrapper)[1]!.trigger('keydown', { key: 'ArrowRight' })
		await flushPromises()
		expect(selected(wrapper)).toBe('Transcript')
		expect(wrapper.find('[data-testid="transcript-empty"]').isVisible()).toBe(true)
	})
})

const section = (w: VueWrapper, name: string) => w.find(`[data-testid="section-${name}-toggle"]`)

describe('FileDetail sections', () => {
	const summary = (w: VueWrapper, name: string) => w.find(`[data-testid="section-${name}-summary"]`).text()

	it('opens tags and fields that have values and keeps links and attachments closed', async () => {
		getFile.mockResolvedValue({
			data: file({
				mimeType: 'image/png', name: 'a.png',
				tags: [{ id: 't', name: 'receipts' }],
				fields: [{ fieldId: 'x', label: 'Vendor', type: 'text', value: 'Acme', provenance: { source: 'user', at: '2026-12-12T00:00:00Z' } }],
				attachments: [attachment('a1', 'workflow', 'text', 'OCR text')],
			}),
		})
		const wrapper = await mount()
		expect(section(wrapper, 'shares').attributes('aria-expanded')).toBe('false')
		expect(summary(wrapper, 'shares')).toBe('Private')
		expect(section(wrapper, 'tags').attributes('aria-expanded')).toBe('true')
		expect(summary(wrapper, 'tags')).toBe('1')
		expect(section(wrapper, 'fields').attributes('aria-expanded')).toBe('true')
		expect(section(wrapper, 'attachments').attributes('aria-expanded')).toBe('false')
		expect(summary(wrapper, 'attachments')).toBe('1')
		expect(wrapper.find('[data-testid="file-attachments"]').exists()).toBe(false)
	})

	it('keeps tags open but other empty sections closed, hides zero counts, and allows several open at once', async () => {
		getFile.mockResolvedValue({ data: file({ mimeType: 'image/png', name: 'a.png' }) })
		const wrapper = await mount()
		expect(section(wrapper, 'tags').attributes('aria-expanded')).toBe('true')
		expect(wrapper.find('[data-testid="file-tags"]').exists()).toBe(true)
		for (const name of ['shares', 'fields', 'attachments']) expect(section(wrapper, name).attributes('aria-expanded')).toBe('false')
		for (const name of ['tags', 'fields', 'attachments']) expect(wrapper.find(`[data-testid="section-${name}-summary"]`).exists()).toBe(false)
		expect(wrapper.text()).not.toContain('This file is private.')

		await section(wrapper, 'shares').trigger('click')
		await section(wrapper, 'attachments').trigger('click')
		await flushPromises()
		expect(section(wrapper, 'shares').attributes('aria-expanded')).toBe('true')
		expect(section(wrapper, 'attachments').attributes('aria-expanded')).toBe('true')
		expect(wrapper.find('[data-testid="share-empty"]').text()).toContain('Create share link')
		expect(wrapper.find('[data-testid="file-attachments"]').text()).toContain('No attachments')
	})

	it('counts live links, and leaves generated transcript data out of attachments without losing the transcript', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getTranscript.mockResolvedValue({ data: transcript() })
		const live = { id: 's1', url: 'https://example.test/s/a', active: true, revokedAt: null, expiresAt: null, hasPassword: false, maxDownloads: null, views: 0, downloads: 0 }
		const revoked = { ...live, id: 's2', active: false, revokedAt: '2026-01-01T00:00:00Z' }
		getFile.mockResolvedValue({ data: file({ shares: [live, revoked], attachments: [...transcriptAttachments, attachment('a1', 'workflow', 'text', 'Summary')] }) })
		const wrapper = await mount()
		expect(summary(wrapper, 'shares')).toBe('1 link')
		expect(summary(wrapper, 'attachments')).toBe('1')

		await section(wrapper, 'attachments').trigger('click')
		await flushPromises()
		const names = wrapper.findAll('[data-testid="file-attachments"] li span.text-highlighted').map(s => s.text())
		expect(names).toEqual(['Summary'])

		await select(wrapper, 'Transcript')
		expect(wrapper.findAll('[data-testid="transcript-segments"] li')).toHaveLength(3)
		await wrapper.find('[data-testid="transcript-actions"]').trigger('keydown', { key: 'Enter' })
		await vi.waitFor(() => expect(document.body.textContent).toContain('Download segments (JSON)'))
	})

	it('keeps open sections open across tabs', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getFile.mockResolvedValue({ data: file() })
		const wrapper = await mount()
		await section(wrapper, 'shares').trigger('click')
		await flushPromises()
		await select(wrapper, 'Properties')
		await select(wrapper, 'Transcript')
		await select(wrapper, 'Overview')
		expect(section(wrapper, 'shares').attributes('aria-expanded')).toBe('true')
		expect(section(wrapper, 'tags').attributes('aria-expanded')).toBe('true')
	})

	it('keeps Overview and Properties free of transcription controls and technical details', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: { jobId: 'j', code: null, error: 'Broken', finishedAt: '2026-12-12T00:00:00Z' } } })
		getFile.mockResolvedValue({ data: file({ media: { durationMs: 5000, format: 'mov', videoCodec: 'h264', audioCodec: 'aac', frameRate: 30, bitrate: 1_000_000, rotation: 0, hasAudio: true, audioChannels: 2, sampleRate: 48000 } }) })
		const wrapper = await mount()
		for (const id of ['file-overview', 'file-properties']) {
			const panel = wrapper.find(`[data-testid="${id}"]`)
			expect(panel.text()).not.toContain('Transcri')
			expect(panel.find('[data-testid="transcription-failed"]').exists()).toBe(false)
		}
		const overview = wrapper.find('[data-testid="file-overview"]').text()
		for (const text of ['video/mp4', 'H.264', '30 fps', 'Mbit/s', '720 × 1280', '0:05']) expect(overview).not.toContain(text)
		expect(wrapper.findAll('[data-testid="file-overview"] dt').map(dt => dt.text())).toEqual(['Folder', 'Uploaded', 'Size'])
		expect(wrapper.find('[data-testid="file-overview-size"]').text()).toBe('10 bytes')
		expect(wrapper.find('[data-testid="file-overview"] [data-testid="file-folder"]').text()).toBe('Root')
		expect(wrapper.find('[data-testid="file-properties"] [data-testid="file-download"]').exists()).toBe(false)
	})
})

describe('FileDetail folder', () => {
	it('says Root only for files outside any folder, and never guesses an unresolved folder', async () => {
		getFile.mockResolvedValue({ data: file({ mimeType: 'image/png', name: 'a.png', folderId: 'not-loaded' }) })
		const wrapper = await mount()
		expect(wrapper.find('[data-testid="file-folder"]').text()).toBe('')

		listFolders.mockResolvedValue({ data: { items: [{ id: 'not-loaded', name: 'Receipts', parentId: null }] } })
		await useFolders().refresh()
		await flushPromises()
		expect(wrapper.find('[data-testid="file-folder"]').text()).toBe('Receipts')
	})
})

describe('FileDetail duplicates', () => {
	const toggle = (w: VueWrapper) => w.find('[data-testid="section-duplicates-toggle"]')
	const copy = (id: string, folderId: string | null, createdAt = '2026-12-11T15:30:00Z') => ({ id, name: 'screenshot-02997.png', folderId, createdAt })
	const copies = { count: 6, files: [copy('c1', null), copy('c2', 'archive'), copy('c3', 'gone')] }

	it('leaves the section out when the file has no copies', async () => {
		getFile.mockResolvedValue({ data: file({ mimeType: 'image/png', name: 'a.png', copies: null }) })
		const wrapper = await mount()
		expect(toggle(wrapper).exists()).toBe(false)
		getFile.mockResolvedValue({ data: file({ id: 'f2', mimeType: 'image/png', name: 'b.png', copies: { count: 0, files: [] } }) })
		await wrapper.setProps({ id: 'f2' })
		await flushPromises()
		expect(toggle(wrapper).exists()).toBe(false)
	})

	it('shows a closed section above Share links with a subtle icon and the number of other copies', async () => {
		getFile.mockResolvedValue({ data: file({ mimeType: 'image/png', name: 'a.png', copies: { count: 1, files: [copy('c1', null)] } }) })
		const wrapper = await mount()
		expect(toggle(wrapper).attributes('aria-expanded')).toBe('false')
		expect(toggle(wrapper).text()).toContain('Duplicates')
		expect(wrapper.find('[data-testid="section-duplicates-summary"]').text()).toBe('1 other copy')
		expect(toggle(wrapper).find('[data-testid="duplicates-icon"]').classes()).toContain('text-warning')
		const order = wrapper.findAll('[data-testid$="-toggle"]').map(t => t.attributes('data-testid'))
		expect(order.slice(0, 2)).toEqual(['section-duplicates-toggle', 'section-shares-toggle'])
		expect(wrapper.find('[data-testid="file-copies"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="section-tags-toggle"] [data-testid="duplicates-icon"]').exists()).toBe(false)
	})

	it('lists copies with their folder and date, links each one, and links to the Duplicates page', async () => {
		listFolders.mockResolvedValue({ data: { items: [{ id: 'archive', name: 'Archive', parentId: null }] } })
		getFile.mockResolvedValue({ data: file({ mimeType: 'image/png', name: 'a.png', copies }) })
		const wrapper = await mount()
		await useFolders().refresh()
		expect(wrapper.find('[data-testid="section-duplicates-summary"]').text()).toBe('6 other copies')
		await toggle(wrapper).trigger('click')
		await flushPromises()

		const rows = wrapper.findAll('[data-testid="file-copy"]')
		expect(rows.map(r => r.attributes('href'))).toEqual(['/?file=c1', '/?folder=archive&file=c2', '/?folder=gone&file=c3'])
		expect(rows[0]!.find('span').text()).toBe('screenshot-02997.png')
		expect(rows[0]!.find('[data-testid="file-copy-folder"]').text()).toBe('Root')
		expect(rows[1]!.find('[data-testid="file-copy-folder"]').text()).toBe('Archive')
		expect(rows[2]!.find('[data-testid="file-copy-folder"]').exists()).toBe(false)
		const time = rows[0]!.find('time')
		expect(time.attributes('datetime')).toBe('2026-12-11T15:30:00Z')
		expect(time.text()).not.toMatch(/\d:\d\d/)
		expect(time.attributes('title')).toMatch(/\d:\d\d/)
		expect(wrapper.find('[data-testid="manage-duplicates"]').attributes('href')).toBe('/duplicates')
		expect(wrapper.find('[data-testid="manage-duplicates"]').text()).toBe('Manage duplicates')
		expect(wrapper.text()).not.toContain('same content')
	})

	it('keeps the section open across tabs and closes it for another file', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getFile.mockResolvedValue({ data: file({ copies }) })
		const wrapper = await mount()
		await toggle(wrapper).trigger('click')
		await section(wrapper, 'shares').trigger('click')
		await flushPromises()
		await select(wrapper, 'Properties')
		await select(wrapper, 'Overview')
		expect(toggle(wrapper).attributes('aria-expanded')).toBe('true')
		expect(section(wrapper, 'shares').attributes('aria-expanded')).toBe('true')

		getFile.mockResolvedValue({ data: file({ id: 'f2', name: 'other.mp4', copies }) })
		await wrapper.setProps({ id: 'f2' })
		await flushPromises()
		expect(toggle(wrapper).attributes('aria-expanded')).toBe('false')
	})
})

describe('FileDetail after transcription', () => {
	it('loads the new transcript when a transcription finishes while live updates are down', async () => {
		getStatus.mockResolvedValue({ data: { active: { jobId: 'j1', state: 'transcribing', progress: 0.1, consumerId: null, canCancel: false, createdAt: '2026-12-12T00:00:00Z' }, failed: null } })
		getFile.mockResolvedValue({ data: file() })
		getTranscript.mockResolvedValue({ data: transcript() })
		vi.useFakeTimers({ shouldAdvanceTime: true })
		try {
			const wrapper = await mount()
			expect(wrapper.find('[data-testid="transcript-tab-busy"]').exists()).toBe(true)
			getStatus.mockResolvedValue({ data: { active: null, failed: null } })
			getFile.mockResolvedValue({ data: file({ attachments: transcriptAttachments }) })

			await vi.advanceTimersByTimeAsync(6_000)
			await flushPromises()

			await vi.waitFor(() => expect(getTranscript).toHaveBeenCalledWith({ path: { fileId: 'f1' } }))
			await flushPromises()
			expect(getTranscript).toHaveBeenCalledTimes(1)
			expect(wrapper.find('[data-testid="transcript-tab-busy"]').exists()).toBe(false)
		}
		finally {
			vi.useRealTimers()
		}
	})

	it('loads the transcript again after a correction found it changed', async () => {
		getStatus.mockResolvedValue({ data: { active: null, failed: null } })
		getFile.mockResolvedValue({ data: file({ attachments: transcriptAttachments }) })
		getTranscript.mockResolvedValue({ data: transcript() })
		const wrapper = await mount()
		await select(wrapper, 'Transcript')
		await vi.waitFor(() => expect(wrapper.findAll('[data-testid="transcript-segment-edit"]').length).toBeGreaterThan(0))
		const calls = getTranscript.mock.calls.length

		wrapper.findComponent({ name: 'TranscriptionTranscript' }).vm.$emit('changed', null)
		await flushPromises()

		await vi.waitFor(() => expect(getTranscript.mock.calls.length).toBe(calls + 1))
		await vi.waitFor(() => expect(wrapper.findAll('[data-testid="transcript-segment-edit"]').length).toBeGreaterThan(0))
	})
})
