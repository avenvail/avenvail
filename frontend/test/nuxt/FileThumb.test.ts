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

	it('keeps the newest text when an older request answers last', async () => {
		let releaseOld!: () => void
		const old = new Promise<void>((resolve) => { releaseOld = resolve })
		vi.stubGlobal('fetch', vi.fn(async (url: string) => {
			if (url === '/text/old') await old
			return new Response(`text of ${url}`)
		}))
		const wrapper = await mount({ id: 'd4', mimeType: docx, textUrl: '/text/old' })
		await wrapper.setProps({ file: { id: 'd4', mimeType: docx, contentUrl: '/c/d4', thumbnailUrl: null, textUrl: '/text/new' } })
		await flushPromises()
		releaseOld()
		await flushPromises()
		expect(wrapper.find('[data-testid="text-thumb"]').text()).toBe('text of /text/new')
		wrapper.unmount()
	})
})

describe('FileThumb for other files', () => {
	it('shows only the thumbnail or text, without a type icon over it', async () => {
		const image = await mountSuspended(FileThumb, { props: { file: { id: 'i1', mimeType: 'application/pdf', contentUrl: '/c/i1', thumbnailUrl: '/thumb/i1' } } })
		expect(image.find('img').exists()).toBe(true)
		expect(image.find('.iconify, [class*="i-lucide"]').exists()).toBe(false)
		image.unmount()

		const text = await mountSuspended(FileThumb, { props: { file: { id: 't1', mimeType: 'text/plain', contentUrl: '/c/t1', thumbnailUrl: null } } })
		await flushPromises()
		expect(text.find('[data-testid="text-thumb"]').exists()).toBe(true)
		expect(text.find('[data-testid="document-badge"]').exists()).toBe(false)
		expect(text.find('.iconify, [class*="i-lucide"]').exists()).toBe(false)
		text.unmount()

		const other = await mountSuspended(FileThumb, { props: { file: { id: 'o1', mimeType: 'application/zip', contentUrl: '/c/o1', thumbnailUrl: null } } })
		expect(other.find('.iconify, [class*="i-lucide"]').exists()).toBe(true)
		other.unmount()
	})
})
