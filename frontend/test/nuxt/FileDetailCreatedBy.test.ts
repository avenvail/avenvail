import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { vi } from 'vitest'
import { afterEach, describe, expect, it } from 'vitest'
import FileDetail from '~/components/FileDetail.vue'
import * as Api from '~/api/generated'

const getFile = Api.getFile as unknown as ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>

afterEach(() => getFile.mockReset())

function detail(createdBy: unknown) {
	return {
		data: {
			id: 'f2', name: 'photo.webp', mimeType: 'image/webp', size: 10, revision: 1, contentUrl: '/api/v1/files/f2/content',
			thumbnailUrl: null, processing: [], runs: [], shares: [], tags: [], fields: [], attachments: [], createdBy,
		},
	}
}

describe('FileDetail for a file a workflow made', () => {
	it('links the workflow, the source file and the run', async () => {
		getFile.mockResolvedValue(detail({ workflowId: 'w1', workflowName: 'Convert to WebP', runId: 'r1', sourceFileId: 'f1', sourceFileName: 'photo.png' }))
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f2' } })
		await flushPromises()

		const line = wrapper.find('[data-testid="file-overview"] [data-testid="file-created-by"]')
		expect(line.text()).toContain('Made by Convert to WebP from photo.png.')
		const links = line.findAll('a').map(a => a.attributes('href'))
		expect(links).toContain('/automations/w1')
		expect(links).toContain('/?file=f1')
		expect(links).toContain('/automations/runs/r1')
		wrapper.unmount()
	})

	it('still says a workflow made it after the workflow, run and source are gone', async () => {
		getFile.mockResolvedValue(detail({ workflowId: 'w1', workflowName: null, runId: null, sourceFileId: null, sourceFileName: null }))
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f2' } })
		await flushPromises()

		const line = wrapper.find('[data-testid="file-created-by"]')
		expect(line.text()).toBe('Made by a deleted workflow.')
		expect(line.find('a').exists()).toBe(false)
		wrapper.unmount()
	})

	it('says nothing for an ordinary upload', async () => {
		getFile.mockResolvedValue(detail(null))
		const wrapper = await mountSuspended(FileDetail, { props: { id: 'f2' } })
		await flushPromises()

		expect(wrapper.find('[data-testid="file-created-by"]').exists()).toBe(false)
		wrapper.unmount()
	})
})
