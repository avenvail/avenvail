import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProcessingPage from '~/pages/settings/processing.vue'
import * as Api from '~/api/generated'
import type { ProcessorSettingsItem } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const list = Api.listProcessorSettings as unknown as Fn
const update = Api.updateProcessorSettings as unknown as Fn

const mib = 1024 * 1024

function item(overrides: Partial<ProcessorSettingsItem>): ProcessorSettingsItem {
	return { id: 'avenvail.images.thumbnails', name: 'Image thumbnails', description: 'Makes previews.', enabled: true, enabledByDefault: true, maxInputBytes: null, maxInputLimit: null, customized: false, ...overrides }
}

afterEach(() => {
	list.mockReset()
	update.mockReset()
	clearNuxtData('processor-settings')
})

describe('processing settings page', () => {
	it('lists processors with translated names and their size limits', async () => {
		list.mockResolvedValue({ data: [
			item({}),
			item({ id: 'avenvail.documents.text', name: 'Document text', maxInputBytes: 100 * mib, maxInputLimit: 100 * mib }),
			item({ id: 'example.plugin.thing', name: 'Plugin thing', description: 'From a plugin.', enabledByDefault: false, enabled: false }),
		] })
		const wrapper = await mountSuspended(ProcessingPage)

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
		const wrapper = await mountSuspended(ProcessingPage)

		await wrapper.find('[data-testid="processor-enabled"]').trigger('click')

		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: false, maxInputBytes: 5 * mib } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-enabled"]').attributes('aria-checked')).toBe('false'))
	})

	it('says when the settings could not be loaded, and retries', async () => {
		list.mockRejectedValueOnce(new Error('offline')).mockResolvedValue({ data: [item({})] })
		const wrapper = await mountSuspended(ProcessingPage)
		const alert = wrapper.find('[data-testid="processing-error"]')
		expect(alert.text()).toContain('Couldn\'t load the processing settings')

		await alert.findAll('button').find(b => b.text() === 'Retry')!.trigger('click')
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-list"]').exists()).toBe(true))
	})
})
