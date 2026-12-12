import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ConnectionsHostedDisclosure, TranscriptionModelManager } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const listModels = vi.mocked(Api.listTranscriptionModels) as unknown as Fn
const download = vi.mocked(Api.downloadTranscriptionModel) as unknown as Fn
const remove = vi.mocked(Api.removeTranscriptionModel) as unknown as Fn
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
	for (const fn of [listModels, download, remove, getHosting, confirmHosting]) fn.mockReset()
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
		await vi.waitFor(() => expect(remove).toHaveBeenCalledWith({ path: { id: 'c1', model: 'small' }, query: { force: true } }))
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
