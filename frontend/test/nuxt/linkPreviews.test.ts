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

	it('lets previews be turned off past invalid hidden fields, keeping their saved values', () => {
		const saved = linkPreviewForm({ enabled: true, title: 'Old', color: '#000000' })
		const form = { ...saved, enabled: false, title: 'New', color: 'nope' }
		expect(linkPreviewError(form)).toBeNull()
		expect(linkPreviewSaveBody(form, saved)).toEqual({ enabled: false, title: 'New', description: null, siteName: null, color: '#000000' })
		expect(linkPreviewSaveBody({ ...form, enabled: true }, saved).color).toBe('NOPE')
	})

	it('refuses a variable that would pass the field limit', () => {
		expect(insertLinkPreviewVariable('by', 'user.name', 'title')).toBe('by {user.name}')
		expect(insertLinkPreviewVariable('x'.repeat(linkPreviewLimit('siteName') - 5), 'file.name', 'siteName')).toBeNull()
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

	it('keeps the form locked while saving, so later edits are not overwritten', async () => {
		mocked(Api.getLinkPreviewSettings).mockResolvedValue({ data: { enabled: true, title: null, description: null, siteName: null, color: null } })
		let finish!: (value: unknown) => void
		mocked(Api.updateLinkPreviewSettings).mockImplementation(() => new Promise((resolve) => { finish = resolve }))
		const wrapper = await mountSuspended(LinkPreviewsPage, { attachTo: document.body })
		const title = document.body.querySelector<HTMLInputElement>('[data-testid="link-preview-title"] input, input[data-testid="link-preview-title"]')!
		title.value = 'Mine'
		title.dispatchEvent(new Event('input'))
		await vi.waitFor(() => expect(document.body.querySelector<HTMLButtonElement>('[data-testid="link-preview-save"]')!.disabled).toBe(false))
		document.body.querySelector<HTMLFormElement>('[data-testid="link-preview-form"]')!.requestSubmit()
		await vi.waitFor(() => expect(document.body.querySelector<HTMLFieldSetElement>('[data-testid="link-preview-form"] fieldset')!.disabled).toBe(true))
		finish({ data: { enabled: true, title: 'Mine', description: null, siteName: null, color: null } })
		await vi.waitFor(() => expect(document.body.querySelector<HTMLFieldSetElement>('[data-testid="link-preview-form"] fieldset')!.disabled).toBe(false))
		expect(title.value).toBe('Mine')
		wrapper.unmount()
	})

	it('shows a retry instead of the form when the settings fail to load', async () => {
		mocked(Api.getLinkPreviewSettings).mockRejectedValueOnce(new Error('offline'))
		const wrapper = await mountSuspended(LinkPreviewsPage, { attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="link-preview-load-error"]')).not.toBeNull())
		expect(document.body.querySelector('[data-testid="link-preview-form"]')).toBeNull()

		mocked(Api.getLinkPreviewSettings).mockResolvedValue({ data: { enabled: true, title: 'Saved', description: null, siteName: null, color: null } })
		const retry = [...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Retry')!
		retry.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="link-preview-form"]')).not.toBeNull())
		expect(document.body.querySelector<HTMLInputElement>('[data-testid="link-preview-title"] input, input[data-testid="link-preview-title"]')!.value).toBe('Saved')
		wrapper.unmount()
	})
})
