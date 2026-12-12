import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import ProcessingPage from '~/pages/settings/processing.vue'
import * as Api from '~/api/generated'
import type { ProcessorSettingsItem, ProcessorStatus } from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const list = Api.listProcessorSettings as unknown as Fn
const update = Api.updateProcessorSettings as unknown as Fn
const reset = Api.resetProcessorSettings as unknown as Fn
const getStatus = Api.getProcessorStatus as unknown as Fn
const startAction = Api.startProcessorAction as unknown as Fn

const mib = 1024 * 1024

function item(overrides: Partial<ProcessorSettingsItem>): ProcessorSettingsItem {
	return { id: 'avenvail.images.thumbnails', name: 'Image thumbnails', description: 'Makes previews.', enabled: true, enabledByDefault: true, maxInputBytes: null, maxInputLimit: null, customized: false, needs: null, connected: true, connectionChoice: false, connectionId: null, needsKey: null, ...overrides }
}

function stat(overrides: Partial<ProcessorStatus>): ProcessorStatus {
	return { id: 'avenvail.images.thumbnails', succeeded: 0, waiting: 0, failed: 0, skipped: 0, outputFiles: 0, outputBytes: 0, pending: [], waitingForConnection: 0, needsSetup: 0, unknownDuration: 0, ...overrides }
}

afterEach(() => {
	list.mockReset()
	update.mockReset()
	reset.mockReset()
	getStatus.mockReset()
	startAction.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	clearNuxtData('processor-settings')
	clearNuxtData('processor-status')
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

	it('says which processors wait for a connection', async () => {
		list.mockResolvedValue({ data: [
			item({ id: 'avenvail.media.poster', name: 'Video thumbnails', needs: 'Media processing', connected: false }),
			item({ id: 'avenvail.media.facts', name: 'Media details', needs: 'Media processing', connected: true }),
		] })
		getStatus.mockResolvedValue({ data: [stat({ id: 'avenvail.media.poster', waitingForConnection: 3 })] })
		const wrapper = await mountPage()
		await flushPromises()

		const poster = wrapper.find('[data-testid="processor-avenvail.media.poster"]')
		expect(poster.find('[data-testid="processor-needs-connection"]').text()).toContain('Needs a connection that provides Media processing.')
		expect(poster.find('a').attributes('href')).toBe('/automations/connections')
		expect(poster.find('[data-testid="processor-status"]').text()).toContain('3 waiting for a connection')
		expect(wrapper.find('[data-testid="processor-avenvail.media.facts"] [data-testid="processor-needs-connection"]').exists()).toBe(false)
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

	it('shows what each processor did and how much space its output uses', async () => {
		list.mockResolvedValue({ data: [item({})] })
		getStatus.mockResolvedValue({ data: [stat({ succeeded: 12, failed: 2, skipped: 1, outputFiles: 12, outputBytes: 3 * mib, pending: ['retry-failed'] })] })
		const wrapper = await mountPage()

		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-status"]').text()).toBe('12 files processed · 2 failed · 1 skipped · 3.0 MiB'))
		expect(wrapper.find('[data-testid="processor-pending"]').text()).toBe('Retrying failed files…')
	})

	it('retries failed files from the menu', async () => {
		list.mockResolvedValue({ data: [item({})] })
		getStatus.mockResolvedValue({ data: [stat({ failed: 2 })] })
		startAction.mockResolvedValue({ data: stat({ failed: 2, pending: ['retry-failed'] }) })
		const wrapper = await mountPage({ attachTo: document.body })
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-status"]').exists()).toBe(true))

		await openMenuItem(wrapper, 'Retry 2 failed files')

		await vi.waitFor(() => expect(startAction).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails', action: 'retry-failed' } }))
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-pending"]').exists()).toBe(true))
	})

	it('asks before turning off a processor with output, and can delete that output too', async () => {
		list.mockResolvedValue({ data: [item({})] })
		getStatus.mockResolvedValue({ data: [stat({ succeeded: 4, outputFiles: 4, outputBytes: mib })] })
		update.mockResolvedValue({ data: item({ enabled: false, customized: true }) })
		startAction.mockResolvedValue({ data: stat({ pending: ['remove-output'] }) })
		const wrapper = await mountPage({ attachTo: document.body })
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-status"]').exists()).toBe(true))

		await wrapper.find('[data-testid="processor-enabled"]').trigger('click')
		await vi.waitFor(() => expect(body('[data-testid="processor-also-delete"]')).not.toBeNull())
		expect(update).not.toHaveBeenCalled()
		body('[data-testid="processor-also-delete"] button, button[data-testid="processor-also-delete"]')!.click()
		await nextTick()
		body('[data-testid="processor-turn-off"]')!.click()

		await vi.waitFor(() => expect(update).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails' }, body: { enabled: false, maxInputBytes: null } }))
		await vi.waitFor(() => expect(startAction).toHaveBeenCalledWith({ path: { id: 'avenvail.images.thumbnails', action: 'remove-output' } }))
	})

	it('turns a processor off without deleting its output by default', async () => {
		list.mockResolvedValue({ data: [item({})] })
		getStatus.mockResolvedValue({ data: [stat({ succeeded: 4, outputFiles: 4, outputBytes: mib })] })
		update.mockResolvedValue({ data: item({ enabled: false, customized: true }) })
		const wrapper = await mountPage({ attachTo: document.body })
		await vi.waitFor(() => expect(wrapper.find('[data-testid="processor-status"]').exists()).toBe(true))

		await wrapper.find('[data-testid="processor-enabled"]').trigger('click')
		await vi.waitFor(() => expect(body('[data-testid="processor-also-delete"]')).not.toBeNull())
		body('[data-testid="processor-turn-off"]')!.click()

		await vi.waitFor(() => expect(update).toHaveBeenCalled())
		expect(startAction).not.toHaveBeenCalled()
	})
})
