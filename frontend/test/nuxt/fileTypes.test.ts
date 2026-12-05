import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it } from 'vitest'
import { AppFileTypesInput } from '#components'

describe('parseFileType', () => {
	it('accepts kinds of files and MIME types, as the server stores them', () => {
		expect(parseFileType(' Image ')).toBe('image')
		expect(parseFileType('image/PNG')).toBe('image/png')
		expect(parseFileType('video/*')).toBe('video/*')
		expect(parseFileType('application/vnd.ms-excel')).toBe('application/vnd.ms-excel')
		for (const bad of ['', 'png', '.png', '*/*', 'image/', 'images', 'other']) expect(parseFileType(bad)).toBeNull()
	})

	it('labels kinds by name and leaves MIME types as typed', () => {
		const t = (key: string) => `[${key}]`
		expect(fileTypeLabel(t, 'document')).toBe('[files.type.document]')
		expect(fileTypeLabel(t, 'image/png')).toBe('image/png')
	})
})

describe('AppFileTypesInput', () => {
	const mounted: { unmount: () => void }[] = []
	afterEach(() => {
		for (const w of mounted.splice(0)) w.unmount()
		document.body.innerHTML = ''
	})

	async function mount(modelValue: string[]) {
		const updates: string[][] = []
		const wrapper = await mountSuspended(AppFileTypesInput, {
			props: { 'modelValue': modelValue, 'onUpdate:modelValue': (v: string[]) => { updates.push(v) } },
			attachTo: document.body,
		})
		mounted.push(wrapper)
		return { wrapper, updates }
	}

	it('adds a typed MIME type and refuses text that is not a type', async () => {
		const { wrapper, updates } = await mount(['image'])
		const menu = wrapper.findComponent({ name: 'UInputMenu' })

		menu.vm.$emit('create', 'application/PDF')
		await nextTick()
		expect(updates.at(-1)).toEqual(['image', 'application/pdf'])

		menu.vm.$emit('create', 'pdf files')
		await nextTick()
		expect(wrapper.find('[role="alert"]').text()).toContain('“pdf files” isn’t a file type')
		expect(updates).toHaveLength(1)
	})
})
