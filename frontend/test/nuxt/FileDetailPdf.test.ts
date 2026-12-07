import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import FileDetail from '~/components/FileDetail.vue'
import * as Api from '~/api/generated'

const getFile = vi.mocked(Api.getFile) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>

afterEach(() => getFile.mockReset())

describe('FileDetail with a PDF', () => {
	it('falls back to the Preview button when the thumbnail fails to load', async () => {
		getFile.mockResolvedValue({
			data: {
				id: 'f1', name: 'locked.pdf', mimeType: 'application/pdf', size: 10, revision: 1, contentUrl: '/api/v1/files/f1/content',
				thumbnailUrl: '/api/v1/files/f1/thumbnail', processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [],
			},
		})
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f1' } })
		await flushPromises()

		const img = wrapper.find('img[alt="locked.pdf"]')
		expect(img.exists()).toBe(true)
		await img.trigger('error')

		expect(wrapper.find('img[alt="locked.pdf"]').exists()).toBe(false)
		expect(wrapper.find('button[aria-label="Open full-screen preview"]').exists()).toBe(false)
		expect(wrapper.findAll('button').some(b => b.text() === 'Preview')).toBe(true)
		wrapper.unmount()
	})
})
