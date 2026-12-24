import { mountSuspended } from '@nuxt/test-utils/runtime'
import { flushPromises } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { SharingUploadLinkDialog } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const createFolder = vi.mocked(Api.createFolder) as unknown as Fn
const listFolders = vi.mocked(Api.listFolders) as unknown as Fn
const createUploadLink = vi.mocked(Api.createUploadLink) as unknown as Fn

afterEach(() => {
	document.body.innerHTML = ''
	vi.mocked(Api.createFolder).mockReset()
	vi.mocked(Api.listFolders).mockReset()
	vi.mocked(Api.createUploadLink).mockReset()
})

describe('SharingUploadLinkDialog', () => {
	it('creates a folder from the picker and files uploads into it', async () => {
		const folder = { id: 'f-new', name: 'From Sam', parentId: null }
		let folders: unknown[] = []
		listFolders.mockImplementation(async () => ({ data: { items: folders } }))
		createFolder.mockImplementation(async () => {
			folders = [folder]
			return { data: folder }
		})
		createUploadLink.mockResolvedValue({ data: { id: 'l1', url: 'https://example.test/u/x', title: 'Photos' } })
		const wrapper = await mountSuspended(SharingUploadLinkDialog, { props: { open: true }, attachTo: document.body })

		const trigger = [...document.body.querySelectorAll('button')].find(b => b.textContent?.includes('Library root'))!
		trigger.click()
		await vi.waitFor(() => expect(document.body.querySelector('input[placeholder="Search or create a folder…"]')).not.toBeNull())
		const search = document.body.querySelector<HTMLInputElement>('input[placeholder="Search or create a folder…"]')!
		search.value = ' From Sam '
		search.dispatchEvent(new Event('input'))
		await vi.waitFor(() => expect(document.body.textContent).toContain('Create folder “ From Sam ”'))
		const option = [...document.body.querySelectorAll<HTMLElement>('[role="option"]')].find(o => o.textContent?.includes('Create folder'))!
		option.click()
		await vi.waitFor(() => expect(createFolder).toHaveBeenCalledWith({ body: { name: 'From Sam', parentId: null } }))

		const title = document.body.querySelector<HTMLInputElement>('form#upload-link-form input')!
		title.value = 'Photos'
		title.dispatchEvent(new Event('input'))
		await vi.waitFor(() => expect(trigger.textContent).toContain('From Sam'))
		document.body.querySelector<HTMLFormElement>('form#upload-link-form')!.requestSubmit()

		await vi.waitFor(() => expect(createUploadLink).toHaveBeenCalled())
		expect((createUploadLink.mock.calls[0]![0] as { body: { folderId: string } }).body.folderId).toBe('f-new')
		wrapper.unmount()
	})

	it('locks the picker while a folder is created and forgets it when the dialog is opened again', async () => {
		const { promise, resolve } = Promise.withResolvers<unknown>()
		listFolders.mockResolvedValue({ data: { items: [{ id: 'f-slow', name: 'Slow', parentId: null }] } })
		createFolder.mockReturnValue(promise)
		const wrapper = await mountSuspended(SharingUploadLinkDialog, { props: { open: true }, attachTo: document.body })
		const submit = () => document.body.querySelector<HTMLButtonElement>('button[form="upload-link-form"]')!
		const picker = () => wrapper.getComponent({ name: 'USelectMenu' })

		picker().vm.$emit('create', 'New')
		await vi.waitFor(() => expect(createFolder).toHaveBeenCalled())
		expect(picker().props('disabled')).toBe(true)
		expect(submit().disabled).toBe(true)

		await wrapper.setProps({ open: false })
		await wrapper.setProps({ open: true })
		expect(submit().disabled).toBe(false)
		listFolders.mockClear()
		resolve({ data: { id: 'f-slow', name: 'Slow', parentId: null } })
		await vi.waitFor(() => expect(listFolders).toHaveBeenCalled())
		await flushPromises()
		expect(picker().props('modelValue')).toBeNull()
		wrapper.unmount()
	})

	it('keeps upload restrictions folded away until opened and summarizes them', async () => {
		listFolders.mockResolvedValue({ data: { items: [] } })
		createUploadLink.mockResolvedValue({ data: { id: 'l1', url: 'https://example.test/u/x', title: 'Photos' } })
		const wrapper = await mountSuspended(SharingUploadLinkDialog, { props: { open: true }, attachTo: document.body })

		const toggle = document.body.querySelector<HTMLButtonElement>('[data-testid="upload-link-restrictions"]')!
		expect(toggle.textContent).toContain('None')
		expect(document.body.querySelector('[data-testid="upload-link-max-files"]')).toBeNull()
		toggle.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="upload-link-max-files"]')).not.toBeNull())
		const maxFiles = document.body.querySelector<HTMLInputElement>('[data-testid="upload-link-max-files"] input, input[data-testid="upload-link-max-files"]')!
		maxFiles.value = '5'
		maxFiles.dispatchEvent(new Event('input', { bubbles: true }))
		maxFiles.dispatchEvent(new Event('change', { bubbles: true }))
		maxFiles.dispatchEvent(new FocusEvent('blur'))
		await vi.waitFor(() => expect(toggle.textContent).toContain('Up to 5 files'))

		const title = document.body.querySelector<HTMLInputElement>('form#upload-link-form input')!
		title.value = 'Photos'
		title.dispatchEvent(new Event('input'))
		document.body.querySelector<HTMLFormElement>('form#upload-link-form')!.requestSubmit()
		await vi.waitFor(() => expect(createUploadLink).toHaveBeenCalled())
		expect((createUploadLink.mock.calls[0]![0] as { body: { maxFiles: number, fileTypes: null } }).body).toMatchObject({ maxFiles: 5, fileTypes: null })
		await vi.waitFor(() => expect(document.body.textContent).toContain('Open upload page'))
		wrapper.unmount()
	})
})
