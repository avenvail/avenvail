import { flushPromises } from '@vue/test-utils'
import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import DocumentViewer from '~/components/files/DocumentViewer.vue'

const convert = vi.hoisted(() => ({ toHtml: vi.fn<(data: ArrayBuffer) => Promise<string>>() }))
mockNuxtImport('wordToHtml', () => (data: ArrayBuffer) => convert.toHtml(data))

const docx = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
const odt = 'application/vnd.oasis.opendocument.text'

function serve(routes: Record<string, string>) {
	const fetch = vi.fn(async (url: string) => url in routes ? new Response(routes[url]) : new Response('', { status: 404 }))
	vi.stubGlobal('fetch', fetch)
	return fetch
}

afterEach(() => {
	vi.unstubAllGlobals()
	convert.toHtml.mockReset()
})

async function mount(mimeType: string, textUrl: string | null, size = 100) {
	const wrapper = await mountSuspended(DocumentViewer, { props: { file: { mimeType, size, contentUrl: '/content' }, textUrl } })
	await flushPromises()
	return wrapper
}

describe('DocumentViewer', () => {
	it('shows a Word document formatted', async () => {
		serve({ '/content': 'zip' })
		convert.toHtml.mockResolvedValue('<h1>Lease agreement</h1><p>Rent is due</p>')
		const wrapper = await mount(docx, '/text')
		expect(wrapper.find('[data-testid="document-html"] h1').text()).toBe('Lease agreement')
		expect(wrapper.find('[data-testid="document-text"]').exists()).toBe(false)
		wrapper.unmount()
	})

	it('falls back to the text when the Word document will not convert', async () => {
		serve({ '/content': 'zip', '/text': 'Lease agreement\n\nRent is due' })
		convert.toHtml.mockRejectedValue(new Error('corrupt'))
		const wrapper = await mount(docx, '/text')
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('Lease agreement\n\nRent is due')
		expect(wrapper.find('[data-testid="document-text-note"]').exists()).toBe(true)
		wrapper.unmount()
	})

	it('opens very large Word documents as text without downloading them', async () => {
		const fetch = serve({ '/text': 'Big' })
		const wrapper = await mount(docx, '/text', maxWordPreviewBytes + 1)
		expect(convert.toHtml).not.toHaveBeenCalled()
		expect(fetch.mock.calls.map(c => c[0])).toEqual(['/text'])
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('Big')
		wrapper.unmount()
	})

	it('shows the text read from other documents', async () => {
		serve({ '/text': 'Minutes of the meeting' })
		const wrapper = await mount(odt, '/text')
		expect(convert.toHtml).not.toHaveBeenCalled()
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('Minutes of the meeting')
		wrapper.unmount()
	})

	it('says when there is no text, and shows it once it is read', async () => {
		serve({ '/text': 'Read at last' })
		const wrapper = await mount(odt, null)
		expect(wrapper.text()).toContain('No text to show')
		await wrapper.setProps({ textUrl: '/text' })
		await flushPromises()
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('Read at last')
		wrapper.unmount()
	})

	it('follows the text when it is read again or removed while open', async () => {
		serve({ '/t1': 'First reading', '/t2': 'Second reading' })
		const wrapper = await mount(odt, '/t1')
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('First reading')

		await wrapper.setProps({ textUrl: '/t2' })
		await flushPromises()
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('Second reading')

		await wrapper.setProps({ textUrl: null })
		await flushPromises()
		expect(wrapper.find('[data-testid="document-text"]').exists()).toBe(false)
		expect(wrapper.text()).toContain('No text to show')
		wrapper.unmount()
	})

	it('keeps the newest text when an older request answers last', async () => {
		let releaseOld!: () => void
		const old = new Promise<void>((resolve) => { releaseOld = resolve })
		vi.stubGlobal('fetch', vi.fn(async (url: string) => {
			if (url === '/t1') await old
			return new Response(url === '/t1' ? 'Old text' : 'New text')
		}))
		const wrapper = await mountSuspended(DocumentViewer, { props: { file: { mimeType: odt, size: 1, contentUrl: '/content' }, textUrl: '/t1' } })
		await wrapper.setProps({ textUrl: '/t2' })
		await flushPromises()
		releaseOld()
		await flushPromises()
		expect(wrapper.find('[data-testid="document-text"]').text()).toBe('New text')
		wrapper.unmount()
	})

	it('leaves a formatted Word preview alone when the text changes', async () => {
		serve({ '/content': 'zip' })
		convert.toHtml.mockResolvedValue('<h1>Lease agreement</h1>')
		const wrapper = await mount(docx, '/t1')
		await wrapper.setProps({ textUrl: null })
		await flushPromises()
		expect(wrapper.find('[data-testid="document-html"] h1').text()).toBe('Lease agreement')
		wrapper.unmount()
	})
})
