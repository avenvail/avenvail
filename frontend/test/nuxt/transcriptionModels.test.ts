import { mountSuspended } from '@nuxt/test-utils/runtime'
import { flushPromises } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ConnectionsHostedDisclosure, TranscriptionModelManager, TranscriptionModelPicker } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const listModels = vi.mocked(Api.listTranscriptionModels) as unknown as Fn
const download = vi.mocked(Api.downloadTranscriptionModel) as unknown as Fn
const remove = vi.mocked(Api.removeTranscriptionModel) as unknown as Fn
const refresh = vi.mocked(Api.refreshTranscriptionModels) as unknown as Fn
const listDraft = vi.mocked(Api.listDraftTranscriptionModels) as unknown as Fn
const getHosting = vi.mocked(Api.getConnectionHosting) as unknown as Fn
const confirmHosting = vi.mocked(Api.confirmConnectionHosting) as unknown as Fn

function model(id: string, status: string, extra: Record<string, unknown> = {}) {
	return {
		id,
		label: id === 'small' ? 'Balanced' : 'Lightweight',
		description: 'A model',
		size: 190_000_000,
		quantization: null,
		translate: true,
		recommended: id === 'small',
		peakMemoryAmd64: null,
		peakMemoryArm64: null,
		status,
		progress: null,
		downloadedBytes: null,
		loaded: false,
		inUse: false,
		errorCode: null,
		error: null,
		connections: [],
		...extra,
	}
}

function list(models: unknown[], canManage = true) {
	return { data: { models, unknownFiles: [], freeBytes: 5_000_000_000, canManage } }
}

afterEach(() => {
	document.body.innerHTML = ''
	for (const fn of [listModels, download, remove, refresh, listDraft, getHosting, confirmHosting]) fn.mockReset()
	clearNuxtState('transcription-model-lists')
	clearNuxtState('transcription-model-generations')
})

describe('TranscriptionModelManager', () => {
	it('downloads a model and shows its progress', async () => {
		listModels.mockResolvedValue(list([model('base', 'available'), model('small', 'installed', { connections: [{ id: 'c1', name: 'Worker', owner: null }] })]))
		download.mockResolvedValue(list([model('base', 'downloading', { progress: 0.5, downloadedBytes: 40_000_000 }), model('small', 'installed')]))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-download-base"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="transcription-model-small"]')!.textContent).toContain('Used by Worker')
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-download-base"]')!.click()
		await vi.waitFor(() => expect(download).toHaveBeenCalledWith({ path: { id: 'c1', model: 'base' } }))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-status-base"]')!.textContent).toContain('of'))
		wrapper.unmount()
	})

	it('warns which connections need a model before removing it', async () => {
		listModels.mockResolvedValue(list([model('small', 'installed', { connections: [{ id: 'c1', name: 'Worker', owner: null }, { id: 'c2', name: 'Calls', owner: 'mia' }] })]))
		remove.mockResolvedValue(list([model('small', 'available')]))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-remove-small"]')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-small"]')!.click()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Worker, Calls transcribe with this model'))
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-confirm"]')!.click()
		await vi.waitFor(() => expect(remove).toHaveBeenCalledWith({ path: { id: 'c1', model: 'small' }, query: {} }))
		wrapper.unmount()
	})

	it('names connections that started using a model since the list loaded, and removes it only when confirmed again', async () => {
		listModels.mockResolvedValue(list([model('small', 'installed')]))
		remove.mockRejectedValueOnce({ data: { code: 'transcription_model_needed', detail: 'Needed', args: { names: 'Calls', count: 1 } } })
		remove.mockResolvedValueOnce(list([model('small', 'available')]))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-remove-small"]')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-small"]')!.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-remove-confirm"]')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-confirm"]')!.click()
		await vi.waitFor(() => expect(document.body.textContent).toContain('Calls transcribes with this model'))
		expect(remove).toHaveBeenCalledTimes(1)
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-confirm"]')!.click()
		await vi.waitFor(() => expect(remove).toHaveBeenLastCalledWith({ path: { id: 'c1', model: 'small' }, query: { force: true } }))
		wrapper.unmount()
	})

	it('loads the list again when mounted instead of showing another worker\'s models', async () => {
		listModels.mockResolvedValueOnce(list([model('small', 'installed')]))
		const first = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-small"]')).not.toBeNull())
		first.unmount()

		let answer!: (value: unknown) => void
		listModels.mockReturnValueOnce(new Promise(resolve => answer = resolve))
		const second = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
		expect(document.body.querySelector('[data-testid="transcription-model-small"]')).toBeNull()
		answer(list([model('base', 'installed')]))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-base"]')).not.toBeNull())
		second.unmount()
	})

	it('keeps the reloaded list when an older picker request answers late', async () => {
		let answer!: (value: unknown) => void
		listModels.mockReturnValueOnce(new Promise(resolve => answer = resolve))
		const picker = await mountSuspended(TranscriptionModelPicker, { props: { connectionId: 'c1', modelValue: 'small' } })
		picker.unmount()

		listModels.mockResolvedValueOnce(list([model('base', 'installed')]))
		const manager = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-base"]')).not.toBeNull())
		answer(list([model('small', 'installed')]))
		await flushPromises()

		expect(document.body.querySelector('[data-testid="transcription-model-base"]')).not.toBeNull()
		expect(document.body.querySelector('[data-testid="transcription-model-small"]')).toBeNull()
		manager.unmount()
	})

	it('keeps checking on a download when the picker loads the list meanwhile', async () => {
		vi.useFakeTimers()
		try {
			listModels.mockResolvedValueOnce(list([model('base', 'downloading', { downloadedBytes: 1 })]))
			const manager = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
			await vi.waitFor(() => expect(listModels).toHaveBeenCalledTimes(1))
			await flushPromises()

			let answer!: (value: unknown) => void
			listModels.mockReturnValueOnce(new Promise(resolve => answer = resolve))
			await vi.advanceTimersByTimeAsync(2000)
			expect(listModels).toHaveBeenCalledTimes(2)
			listModels.mockResolvedValueOnce(list([model('base', 'downloading', { downloadedBytes: 2 })]))
			const picker = await mountSuspended(TranscriptionModelPicker, { props: { connectionId: 'c1', modelValue: 'base' } })
			await flushPromises()
			answer(list([model('base', 'downloading', { downloadedBytes: 1 })]))
			await flushPromises()

			listModels.mockResolvedValue(list([model('base', 'installed')]))
			await vi.advanceTimersByTimeAsync(2000)
			expect(listModels.mock.calls.length).toBeGreaterThanOrEqual(4)
			picker.unmount()
			manager.unmount()
		}
		finally {
			vi.useRealTimers()
		}
	})

	it('stops checking on a download once the section is gone', async () => {
		vi.useFakeTimers()
		try {
			let answer!: (value: unknown) => void
			listModels.mockReturnValueOnce(new Promise(resolve => answer = resolve))
			const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
			wrapper.unmount()
			answer(list([model('base', 'downloading', { downloadedBytes: 1 })]))
			await vi.runAllTimersAsync()
			expect(listModels).toHaveBeenCalledTimes(1)
		}
		finally {
			vi.useRealTimers()
		}
	})

	it('retries after the list failed to load', async () => {
		listModels.mockRejectedValueOnce({ data: { code: 'worker_unreachable', detail: 'Unreachable' } })
		listModels.mockResolvedValueOnce(list([model('small', 'installed')]))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-models-error"]')).not.toBeNull())
		const retry = [...document.body.querySelectorAll<HTMLButtonElement>('[data-testid="transcription-models-error"] button')].find(b => b.textContent?.includes('Retry'))!
		retry.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-small"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="transcription-models-error"]')).toBeNull()
		wrapper.unmount()
	})

	it('shows the models of the connection it is given now', async () => {
		listModels.mockImplementation(async (options: unknown) => (options as { path: { id: string } }).path.id === 'c1'
			? list([model('small', 'installed')])
			: list([model('base', 'installed')]))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-small"]')).not.toBeNull())

		await wrapper.setProps({ connectionId: 'c2' })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-base"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="transcription-model-small"]')).toBeNull()
		wrapper.unmount()
	})

	it('shows members what is installed without the controls', async () => {
		listModels.mockResolvedValue(list([model('base', 'available'), model('small', 'installed')], false))
		const wrapper = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.textContent).toContain('An admin installs models'))
		expect(document.body.querySelector('[data-testid="transcription-model-download-base"]')).toBeNull()
		expect(document.body.querySelector('[data-testid="transcription-models-refresh"]')).toBeNull()
		wrapper.unmount()
	})
})

type PickerItem = { value: string, installed: boolean }

function offered(wrapper: Awaited<ReturnType<typeof mountSuspended>>) {
	return (wrapper.findComponent({ name: 'USelectMenu' }).props('items') as PickerItem[]).map(i => `${i.value}${i.installed ? '' : ' (not installed)'}`)
}

describe('TranscriptionModelPicker', () => {
	it('offers installed models and keeps a chosen one that is not installed', async () => {
		listModels.mockResolvedValue(list([model('base', 'available'), model('small', 'installed'), model('large-v3-turbo', 'downloading')]))
		const wrapper = await mountSuspended(TranscriptionModelPicker, { props: { connectionId: 'c1', modelValue: 'small' } })
		await vi.waitFor(() => expect(offered(wrapper)).toEqual(['small']))

		await wrapper.setProps({ modelValue: 'base' })
		expect(offered(wrapper)).toEqual(['small', 'base (not installed)'])
		expect(wrapper.find('[data-testid="transcription-model-not-installed"]').text()).toContain('Install it under Models')
	})

	it('allows the default during setup before anything is installed', async () => {
		listDraft.mockResolvedValue(list([model('base', 'available'), model('small', 'available')]))
		const draft = { typeId: 'avenvail.transcription.worker', settings: {} }
		const wrapper = await mountSuspended(TranscriptionModelPicker, { props: { draft, modelValue: 'small' } })
		await wrapper.findComponent({ name: 'USelectMenu' }).vm.$emit('update:open', true)
		await vi.waitFor(() => expect(offered(wrapper)).toEqual(['small (not installed)']))
		expect(wrapper.find('[data-testid="transcription-model-not-installed"]').text()).toContain('once it\'s saved')
	})

	it('forgets the setup list when the address changes', async () => {
		let late!: (value: unknown) => void
		listDraft.mockReturnValueOnce(new Promise((resolve) => { late = resolve }))
		listDraft.mockResolvedValueOnce(list([model('small', 'available')]))
		const wrapper = await mountSuspended(TranscriptionModelPicker, { props: { draft: { typeId: 'avenvail.transcription.worker', settings: { url: 'http://a:8080' } }, modelValue: 'small' } })
		await wrapper.findComponent({ name: 'USelectMenu' }).vm.$emit('update:open', true)

		await wrapper.setProps({ draft: { typeId: 'avenvail.transcription.worker', settings: { url: 'http://b:8080' } } })
		late(list([model('small', 'installed')]))
		await flushPromises()
		expect(offered(wrapper)).toEqual(['small (not installed)'])
		expect(wrapper.find('[data-testid="transcription-model-not-installed"]').exists()).toBe(false)

		await wrapper.findComponent({ name: 'USelectMenu' }).vm.$emit('update:open', true)
		await vi.waitFor(() => expect(wrapper.find('[data-testid="transcription-model-not-installed"]').exists()).toBe(true))
		expect(offered(wrapper)).toEqual(['small (not installed)'])
		expect(listDraft).toHaveBeenLastCalledWith({ body: { typeId: 'avenvail.transcription.worker', settings: { url: 'http://b:8080' } } })
	})

	it('keeps the setup list when only the chosen model changes', async () => {
		listDraft.mockResolvedValue(list([model('base', 'available'), model('small', 'available')]))
		const draft = (chosen: string) => ({ typeId: 'avenvail.transcription.worker', settings: { url: 'http://a:8080', model: chosen } })
		const wrapper = await mountSuspended(TranscriptionModelPicker, { props: { draft: draft('small'), modelValue: 'small' } })
		await wrapper.findComponent({ name: 'USelectMenu' }).vm.$emit('update:open', true)
		await vi.waitFor(() => expect(wrapper.find('[data-testid="transcription-model-not-installed"]').exists()).toBe(true))

		await wrapper.setProps({ draft: draft('base'), modelValue: 'base' })
		await flushPromises()

		expect(wrapper.find('[data-testid="transcription-model-not-installed"]').exists()).toBe(true)
		expect(offered(wrapper)).toEqual(['base (not installed)'])
		expect(listDraft).toHaveBeenCalledTimes(1)
	})

	it('follows installs and removals made in the Models section', async () => {
		listModels.mockResolvedValue(list([model('base', 'available'), model('small', 'installed')]))
		refresh.mockResolvedValue(list([model('base', 'installed'), model('small', 'installed')]))
		remove.mockResolvedValue(list([model('base', 'installed'), model('small', 'available')]))
		const picker = await mountSuspended(TranscriptionModelPicker, { props: { connectionId: 'c1', modelValue: 'small' } })
		const manager = await mountSuspended(TranscriptionModelManager, { props: { connectionId: 'c1' }, attachTo: document.body })
		await vi.waitFor(() => expect(offered(picker)).toEqual(['small']))

		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-models-refresh"]')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-models-refresh"]')!.click()
		await vi.waitFor(() => expect(offered(picker)).toEqual(['base', 'small']))

		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-small"]')!.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="transcription-model-remove-confirm"]')).not.toBeNull())
		document.body.querySelector<HTMLButtonElement>('[data-testid="transcription-model-remove-confirm"]')!.click()
		await vi.waitFor(() => expect(offered(picker)).toEqual(['base', 'small (not installed)']))
		manager.unmount()
	})
})

describe('ConnectionsHostedDisclosure', () => {
	it('names the provider and host, and confirms for the address shown', async () => {
		const destination = { origin: 'https://api.openai.com:443', host: 'api.openai.com', hosted: true }
		getHosting.mockResolvedValue({ data: { destination, provider: 'OpenAI', uses: [] } })
		confirmHosting.mockResolvedValue({ data: { destination, provider: 'OpenAI', uses: ['automatic'] } })
		const wrapper = await mountSuspended(ConnectionsHostedDisclosure, { props: { connectionId: 'c1', use: 'automatic', what: 'Recordings' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.textContent).toContain('Recordings go to OpenAI at api.openai.com'))
		document.body.querySelector<HTMLButtonElement>('[data-testid="hosted-disclosure-confirm"]')!.click()
		await vi.waitFor(() => expect(confirmHosting).toHaveBeenCalledWith({ path: { id: 'c1' }, body: { use: 'automatic', destination: 'https://api.openai.com:443' } }))
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="hosted-disclosure-confirmed"]')).not.toBeNull())
		wrapper.unmount()
	})

	it('says local destinations stay on the network and asks nothing', async () => {
		getHosting.mockResolvedValue({ data: { destination: { origin: 'http://speaches:8000', host: 'speaches', hosted: false }, provider: 'Speaches', uses: [] } })
		const wrapper = await mountSuspended(ConnectionsHostedDisclosure, { props: { connectionId: 'c1', use: 'automatic', what: 'Recordings' }, attachTo: document.body })

		await vi.waitFor(() => expect(document.body.textContent).toContain('Recordings stay on your network'))
		expect(document.body.querySelector('[data-testid="hosted-disclosure-confirm"]')).toBeNull()
		wrapper.unmount()
	})
})
