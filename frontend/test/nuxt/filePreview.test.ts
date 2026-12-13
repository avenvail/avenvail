import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { vi } from 'vitest'
import { afterEach, describe, expect, it } from 'vitest'
import FilePreview from '~/components/files/FilePreview.vue'
import * as Api from '~/api/generated'
import { file } from './helpers'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getTranscript = Api.getTranscript as unknown as Fn

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	getTranscript.mockReset()
	mounted.splice(0).forEach(w => w.unmount())
	document.body.innerHTML = ''
})

async function preview(hasTranscript: boolean) {
	getTranscript.mockResolvedValue({ data: null })
	const item = file('f1', undefined, { name: 'talk.mp3', mimeType: 'audio/mpeg', hasTranscript })
	const wrapper = await mountSuspended(FilePreview, { props: { id: 'f1', items: [item] }, attachTo: document.body })
	mounted.push(wrapper)
	await flushPromises()
}

describe('File preview captions', () => {
	it('asks for a transcript only when the file has one', async () => {
		await preview(false)
		expect(getTranscript).not.toHaveBeenCalled()

		mounted.splice(0).forEach(w => w.unmount())
		await preview(true)
		expect(getTranscript).toHaveBeenCalledWith({ path: { fileId: 'f1' } })
	})

	it('goes by the attachments of a file opened from a direct link', async () => {
		getTranscript.mockResolvedValue({ data: null })
		const { hasTranscript: _, ...item } = file('f1', undefined, { name: 'talk.mp3', mimeType: 'audio/mpeg' })
		const wrapper = await mountSuspended(FilePreview, { props: { id: 'f1', items: [{ ...item, attachments: [] }] }, attachTo: document.body })
		mounted.push(wrapper)
		await flushPromises()

		expect(getTranscript).not.toHaveBeenCalled()
	})
})
