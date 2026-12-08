import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import FileDetail from '~/components/FileDetail.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getFile = Api.getFile as unknown as Fn
const reprocess = Api.reprocessFile as unknown as Fn

afterEach(() => {
	getFile.mockReset()
	reprocess.mockReset()
})

function detail(processing: unknown[]) {
	return {
		id: 'f1', name: 'big.png', mimeType: 'image/png', size: 10, revision: 1, contentUrl: '/api/v1/files/f1/content',
		thumbnailUrl: null, processing, runs: [], shares: [], tags: [], fields: [], attachments: [],
	}
}

describe('FileDetail with a skipped processor', () => {
	it('says why it was skipped and runs it on request', async () => {
		const skipped = { processor: 'avenvail.images.thumbnails', name: 'Image thumbnails', state: 'skipped', error: null, updatedAt: '2026-12-07T00:00:00Z', skipReason: 'too_large', errorKind: null }
		getFile.mockResolvedValue({ data: detail([skipped]) })
		reprocess.mockResolvedValue({ data: detail([{ ...skipped, state: 'queued', skipReason: null }]) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		await flushPromises()

		const note = wrapper.find('[data-testid="processing-skipped"]')
		expect(note.text()).toContain('Image thumbnails skipped this file because it is over the size limit.')
		await note.find('button').trigger('click')

		await vi.waitFor(() => expect(reprocess).toHaveBeenCalledWith({ path: { id: 'f1' }, query: { processor: 'avenvail.images.thumbnails' } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processing-skipped"]').exists()).toBe(false))
		wrapper.unmount()
	})

	it('says when a file is too large for the processor and offers no run', async () => {
		getFile.mockResolvedValue({ data: detail([{ processor: 'avenvail.media.poster', name: 'Video thumbnails', state: 'skipped', error: null, updatedAt: '2026-12-07T00:00:00Z', skipReason: 'over_processor_limit', errorKind: null }]) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		await flushPromises()

		const note = wrapper.find('[data-testid="processing-skipped"]')
		expect(note.text()).toContain('Video thumbnails skipped this file because the file is larger than it can ever handle.')
		expect(note.find('button').exists()).toBe(false)
		wrapper.unmount()
	})

	it('says whether retrying a failed processor can help', async () => {
		getFile.mockResolvedValue({ data: detail([{ processor: 'avenvail.images.thumbnails', name: 'Image thumbnails', state: 'failed', error: 'The image is damaged.', updatedAt: '2026-12-07T00:00:00Z', skipReason: null, errorKind: 'permanent' }]) })
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		await flushPromises()

		expect(wrapper.find('[data-testid="preview-failed"]').text()).toContain('The image is damaged. Retrying won\'t help unless the file changes.')
		wrapper.unmount()
	})
})
