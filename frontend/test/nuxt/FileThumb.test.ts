import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import FileThumb from '~/components/files/FileThumb.vue'

class ImmediateObserver {
	constructor(private callback: IntersectionObserverCallback) {}
	observe(target: Element) {
		this.callback([{ target, isIntersecting: true } as unknown as IntersectionObserverEntry], this as unknown as IntersectionObserver)
	}

	disconnect() {}
}

const docx = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
let fetch: ReturnType<typeof vi.fn>

beforeEach(() => {
	vi.stubGlobal('IntersectionObserver', ImmediateObserver)
	fetch = vi.fn(async (url: string) => new Response(`text of ${url}`))
	vi.stubGlobal('fetch', fetch)
})
afterEach(() => vi.unstubAllGlobals())

const mount = (file: { id: string, mimeType: string, textUrl?: string | null }) =>
	mountSuspended(FileThumb, { props: { file: { contentUrl: `/c/${file.id}`, thumbnailUrl: null, ...file } } })

describe('FileThumb for documents', () => {
	it('shows the start of the text read from a document, with its type', async () => {
		const wrapper = await mount({ id: 'd1', mimeType: docx, textUrl: '/text/d1' })
		await flushPromises()
		expect(wrapper.find('[data-testid="text-thumb"]').text()).toBe('text of /text/d1')
		expect(wrapper.find('[data-testid="document-badge"]').exists()).toBe(true)
		expect(fetch).toHaveBeenCalledWith('/text/d1', expect.anything())
		wrapper.unmount()
	})

	it('shows the type icon until the text has been read, then the text', async () => {
		const wrapper = await mount({ id: 'd2', mimeType: docx, textUrl: null })
		await flushPromises()
		expect(wrapper.find('[data-testid="text-thumb"]').exists()).toBe(false)
		expect(fetch).not.toHaveBeenCalled()

		await wrapper.setProps({ file: { id: 'd2', mimeType: docx, contentUrl: '/c/d2', thumbnailUrl: null, textUrl: '/text/d2' } })
		await flushPromises()
		expect(wrapper.find('[data-testid="text-thumb"]').text()).toBe('text of /text/d2')
		wrapper.unmount()
	})

	it('never fetches the document itself', async () => {
		const wrapper = await mount({ id: 'd3', mimeType: 'application/msword', textUrl: '/text/d3' })
		await flushPromises()
		expect(fetch).not.toHaveBeenCalled()
		wrapper.unmount()
	})
})
