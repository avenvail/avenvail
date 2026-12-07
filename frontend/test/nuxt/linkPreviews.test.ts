import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import LinkPreviewsPage from '~/pages/settings/link-previews.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const mocked = (fn: unknown) => fn as Fn

const values = { 'file.name': 'shot.png', 'file.size': '1.2 MB', 'file.width': '' }

describe('link preview templates', () => {
	it('fills known variables, keeps unknown ones and trims', () => {
		expect(renderLinkPreview('  {file.name} ({file.size}) {file.nope} {file.width} ', values)).toBe('shot.png (1.2 MB) {file.nope}')
	})

	it('falls back like share pages when a template is empty', () => {
		const form = linkPreviewForm()
		expect(linkPreviewSample(form, values)).toEqual({ title: 'shot.png', description: null, siteName: 'Avenvail', color: null })
		form.title = '{file.width}'
		form.siteName = 'Shots of {file.name}'
		form.color = '#abcdef'
		expect(linkPreviewSample(form, values)).toMatchObject({ title: 'shot.png', siteName: 'Shots of shot.png', color: '#abcdef' })
	})

	it('validates colours and lengths and sends blanks as null', () => {
		const form = linkPreviewForm({ enabled: true, color: 'red' })
		expect(linkPreviewError(form)).toBe('colorInvalid')
		form.color = '#7560c5'
		form.title = 'x'.repeat(linkPreviewLimit('title') + 1)
		expect(linkPreviewError(form)).toBe('titleTooLong')
		form.title = '  '
		expect(linkPreviewError(form)).toBeNull()
		expect(linkPreviewBody(form)).toEqual({ enabled: true, title: null, description: null, siteName: null, color: '#7560C5' })
	})
})

describe('link previews page', () => {
	afterEach(() => {
		document.body.innerHTML = ''
		mocked(Api.getLinkPreviewSettings).mockReset()
		mocked(Api.updateLinkPreviewSettings).mockReset()
		clearNuxtData('link-previews')
	})

	it('previews the saved template and saves changes', async () => {
		mocked(Api.getLinkPreviewSettings).mockResolvedValue({ data: { enabled: true, title: '{file.name}!', description: null, siteName: 'My shots', color: '#112233' } })
		mocked(Api.updateLinkPreviewSettings).mockImplementation(async (options: unknown) => ({ data: (options as { body: Api.ShareEmbedSettings }).body }))
		const wrapper = await mountSuspended(LinkPreviewsPage, { attachTo: document.body })

		const sample = () => document.body.querySelector('[data-testid="link-preview-sample"]')!.textContent!
		expect(sample()).toContain('screenshot.png!')
		expect(sample()).toContain('My shots')

		const description = document.body.querySelector<HTMLTextAreaElement>('[data-testid="link-preview-description"] textarea, textarea[data-testid="link-preview-description"]')!
		description.value = 'Size {file.size}'
		description.dispatchEvent(new Event('input'))
		description.dispatchEvent(new Event('focus'))
		await vi.waitFor(() => expect(sample()).toContain('Size 1.2 MiB'))

		document.body.querySelector<HTMLFormElement>('[data-testid="link-preview-form"]')!.requestSubmit()
		await vi.waitFor(() => expect(Api.updateLinkPreviewSettings).toHaveBeenCalled())
		expect(mocked(Api.updateLinkPreviewSettings).mock.calls[0]![0]).toEqual({ body: { enabled: true, title: '{file.name}!', description: 'Size {file.size}', siteName: 'My shots', color: '#112233' } })
		wrapper.unmount()
	})
})
