import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProcessingPage from '~/pages/settings/processing.vue'
import * as Api from '~/api/generated'
import type { ProcessorSettingsItem } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const list = Api.listProcessorSettings as unknown as Fn
const update = Api.updateProcessorSettings as unknown as Fn
const reset = Api.resetProcessorSettings as unknown as Fn

const mib = 1024 * 1024

function item(overrides: Partial<ProcessorSettingsItem>): ProcessorSettingsItem {
	return { id: 'avenvail.images.thumbnails', name: 'Image thumbnails', description: 'Makes previews.', enabled: true, enabledByDefault: true, maxInputBytes: null, maxInputLimit: null, customized: false, ...overrides }
}

afterEach(() => {
	list.mockReset()
	update.mockReset()
	reset.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	clearNuxtData('processor-settings')
})

async function openMenuItem(wrapper: Awaited<ReturnType<typeof mountSuspended>>, label: string) {
	await wrapper.find('[data-testid="processor-menu"]').trigger('keydown', { key: 'Enter' })
	await vi.waitFor(() => expect(document.body.querySelector('[role="menu"]')).not.toBeNull())
	;[...document.body.querySelectorAll<HTMLElement>('[role="menuitem"]')].find(i => i.textContent?.trim() === label)!.click()
	await nextTick()
}

const mounted: { unmount: () => void }[] = []

async function mountPage(options?: Parameters<typeof mountSuspended>[1]) {
	const wrapper = await mountSuspended(ProcessingPage, options)
	mounted.push(wrapper)
	return wrapper
}

const body = <T extends HTMLElement = HTMLElement>(selector: string) => document.body.querySelector<T>(selector)

describe('processing settings page', () => {
	it('lists processors with translated names and their size limits', async () => {
		list.mockResolvedValue({ data: [
			item({}),
			item({ id: 'avenvail.documents.text', name: 'Document text', maxInputBytes: 100 * mib, maxInputLimit: 100 * mib }),
			item({ id: 'example.plugin.thing', name: 'Plugin thing', description: 'From a plugin.', enabledByDefault: false, enabled: false }),
		] })
		const wrapper = await mountPage()

		const images = wrapper.find('[data-testid="processor-avenvail.images.thumbnails"]')
		expect(images.text()).toContain('Image thumbnails')
		expect(images.find('[data-testid="processor-limit"]').text()).toBe('Any file size')
		expect(wrapper.find('[data-testid="processor-avenvail.documents.text"] [data-testid="processor-limit"]').text()).toBe('Files up to 100.0 MiB')

		const plugin = wrapper.find('[data-testid="processor-example.plugin.thing"]')
		expect(plugin.text()).toContain('Plugin thing')
		expect(plugin.text()).toContain('From a plugin.')
		expect(plugin.text()).toContain('Off by default')
	})

	it('turns a processor off and keeps its custom limit', async () => {
		list.mockResolvedValue({ data: [item({ maxInputBytes: 5 * mib, customized: true })] })
		update.mockImplementation(async (opts: unknown) => {
			const { body } = opts as { body: { enabled: boolean, maxInputBytes: number | null } }
			return { data: item({ enabled: body.enabled, maxInputBytes: body.maxInputBytes, customized: true }) }
		})
		const wrapper = await mountPage()

		await wrapper.find('[data-testid="processor-enabled"]').trigger('click')

		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: false, maxInputBytes: 5 * mib } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-enabled"]').attributes('aria-checked')).toBe('false'))
	})

	it('says when the settings could not be loaded, and retries', async () => {
		list.mockRejectedValueOnce(new Error('offline')).mockResolvedValue({ data: [item({})] })
		const wrapper = await mountPage()
		const alert = wrapper.find('[data-testid="processing-error"]')
		expect(alert.text()).toContain('Couldn\'t load the processing settings')

		await alert.findAll('button').find(b => b.text() === 'Retry')!.trigger('click')
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-list"]').exists()).toBe(true))
	})

	it('locks a processor while its change is saving, so a second change waits', async () => {
		list.mockResolvedValue({ data: [item({}), item({ id: 'avenvail.documents.text', name: 'Document text' })] })
		let finish!: (value: unknown) => void
		update.mockImplementationOnce(() => new Promise((resolve) => { finish = resolve }))
		update.mockResolvedValue({ data: item({ id: 'avenvail.documents.text', name: 'Document text', enabled: false, customized: true }) })
		const wrapper = await mountPage()
		const images = () => wrapper.find('[data-testid="processor-avenvail.images.thumbnails"]')
		const text = () => wrapper.find('[data-testid="processor-avenvail.documents.text"]')

		await images().find('[data-testid="processor-enabled"]').trigger('click')
		await vi.waitFor(() => expect(images().find('[data-testid="processor-enabled"]').attributes('disabled')).toBeDefined())
		expect(images().find('[data-testid="processor-menu"]').attributes('disabled')).toBeDefined()

		await text().find('[data-testid="processor-enabled"]').trigger('click')
		await vi.waitFor(() => expect(update).toHaveBeenCalledTimes(2))
		await vi.waitFor(() => expect(text().find('[data-testid="processor-enabled"]').attributes('disabled')).toBeUndefined())
		expect(images().find('[data-testid="processor-enabled"]').attributes('disabled')).toBeDefined()

		finish({ data: item({ enabled: false, customized: true }) })
		await vi.waitFor(() => expect(images().find('[data-testid="processor-enabled"]').attributes('disabled')).toBeUndefined())
	})

	it('keeps an exact limit when it is saved unchanged, and saves a new one in MiB', async () => {
		const exact = 1536 * 1024 + 7
		list.mockResolvedValue({ data: [item({ maxInputBytes: exact, customized: true })] })
		update.mockImplementation(async (opts: unknown) => ({ data: item({ ...(opts as { body: object }).body, customized: true }) }))
		const wrapper = await mountPage({ attachTo: document.body })

		await openMenuItem(wrapper, 'Change size limit')
		await vi.waitFor(() => expect(body('[data-testid="processor-limit-save"]')).not.toBeNull())
		expect(body<HTMLInputElement>('[data-testid="processor-limit-input"] input, input[data-testid="processor-limit-input"]')!.value).toBe('1.500007')
		body('[data-testid="processor-limit-save"]')!.click()
		await vi.waitFor(() => expect(update).toHaveBeenLastCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: true, maxInputBytes: exact } }))

		await vi.waitFor(() => expect(body('[data-testid="processor-limit-save"]')).toBeNull())
		await openMenuItem(wrapper, 'Change size limit')
		await vi.waitFor(() => expect(body('[data-testid="processor-unlimited"]')).not.toBeNull())
		body('[data-testid="processor-unlimited"] button, button[data-testid="processor-unlimited"]')!.click()
		await nextTick()
		body('[data-testid="processor-limit-save"]')!.click()
		await vi.waitFor(() => expect(update).toHaveBeenLastCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: true, maxInputBytes: null } }))
	})

	it('restores a customized processor to its defaults', async () => {
		list.mockResolvedValue({ data: [item({ enabled: false, customized: true })] })
		reset.mockResolvedValue({ data: item({}) })
		const wrapper = await mountPage({ attachTo: document.body })

		await openMenuItem(wrapper, 'Restore defaults')

		await vi.waitFor(() => expect(reset).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails' } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-enabled"]').attributes('aria-checked')).toBe('true'))
	})

	it('keeps a limit of a few bytes when it is saved unchanged', async () => {
		list.mockResolvedValue({ data: [item({ maxInputBytes: 3, customized: true })] })
		update.mockImplementation(async (opts: unknown) => ({ data: item({ ...(opts as { body: object }).body, customized: true }) }))
		const wrapper = await mountPage({ attachTo: document.body })

		await openMenuItem(wrapper, 'Change size limit')
		await vi.waitFor(() => expect(body('[data-testid="processor-limit-save"]')).not.toBeNull())
		body('[data-testid="processor-limit-save"]')!.click()

		await vi.waitFor(() => expect(update).toHaveBeenLastCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: true, maxInputBytes: 3 } }))
	})
})
