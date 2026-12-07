import { flushPromises } from '@vue/test-utils'
import { mockNuxtImport, mountSuspended } from '@nuxt/test-utils/runtime'
import { nextTick } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { FilesPdfViewer } from '#components'

const loader = vi.hoisted(() => ({ load: vi.fn() }))
mockNuxtImport('loadPdfjs', () => () => loader.load())

class RenderingCancelledException extends Error {
	override name = 'RenderingCancelledException'
}

function fakePdfjs(render: (n: number) => Promise<void>) {
	const getDocument = vi.fn(() => {
		const doc = {
			numPages: 2,
			getPage: vi.fn(async (n: number) => ({
				getViewport: ({ scale }: { scale: number }) => ({ width: 100 * scale, height: 140 * scale }),
				render: () => ({ promise: render(n), cancel: vi.fn() }),
			})),
		}
		return { promise: Promise.resolve(doc), onPassword: null, destroy: vi.fn(async () => {}) }
	})
	return { getDocument, PasswordResponses: { NEED_PASSWORD: 1, INCORRECT_PASSWORD: 2 } }
}

class ImmediateObserver {
	constructor(private callback: IntersectionObserverCallback) {}
	observe(target: Element) {
		this.callback([{ target, isIntersecting: true } as unknown as IntersectionObserverEntry], this as unknown as IntersectionObserver)
	}

	disconnect() {}
}

const mounted: { unmount: () => void }[] = []

async function settle() {
	for (let i = 0; i < 5; i++) {
		await flushPromises()
		await nextTick()
	}
}

beforeEach(() => {
	vi.stubGlobal('IntersectionObserver', ImmediateObserver)
	HTMLCanvasElement.prototype.getContext = vi.fn() as never
})

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	loader.load.mockReset()
	vi.unstubAllGlobals()
})

async function mount() {
	const wrapper = await mountSuspended(FilesPdfViewer, { props: { url: '/api/v1/files/f1/content' } })
	mounted.push(wrapper)
	await settle()
	return wrapper
}

describe('PdfViewer', () => {
	it('shows an error on a page that fails to render, and draws it on retry', async () => {
		let failPage2 = true
		loader.load.mockResolvedValue(fakePdfjs(async (n) => {
			if (n === 2 && failPage2) throw new Error('broken content stream')
		}))
		const wrapper = await mount()

		expect(wrapper.find('[data-testid="pdf-page"]').text()).toBe('Page 1 of 2')
		const errors = wrapper.findAll('[data-testid="pdf-page-error"]')
		expect(errors).toHaveLength(1)
		expect(errors[0]!.element.closest('[data-page]')!.getAttribute('data-page')).toBe('2')
		expect(wrapper.find('[data-page="1"] canvas').exists()).toBe(true)

		failPage2 = false
		await errors[0]!.find('button').trigger('click')
		await settle()
		expect(wrapper.find('[data-testid="pdf-page-error"]').exists()).toBe(false)
		expect(wrapper.find('[data-page="2"] canvas').exists()).toBe(true)
	})

	it('treats a cancelled render as no error, so the page renders again later', async () => {
		let cancel = true
		loader.load.mockResolvedValue(fakePdfjs(async () => {
			if (cancel) {
				cancel = false
				throw new RenderingCancelledException('cancelled')
			}
		}))
		const wrapper = await mount()

		expect(wrapper.find('[data-testid="pdf-page-error"]').exists()).toBe(false)
		await wrapper.find('button[aria-label="Zoom in"]').trigger('click')
		await settle()
		expect(wrapper.findAll('canvas')).toHaveLength(2)
	})

	it('does not open the document if it closes while pdf.js is still loading', async () => {
		const pdfjs = fakePdfjs(async () => {})
		let finish!: (value: unknown) => void
		loader.load.mockReturnValue(new Promise((resolve) => { finish = resolve }))
		const wrapper = await mountSuspended(FilesPdfViewer, { props: { url: '/api/v1/files/f1/content' } })

		wrapper.unmount()
		finish(pdfjs)
		await flushPromises()

		expect(pdfjs.getDocument).not.toHaveBeenCalled()
	})
})
