import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { VueWrapper } from '@vue/test-utils'
import type { Component } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AutomationsTestDialog, USelectMenu } from '#components'

vi.mock('~/api/generated', async original => ({
	...await original<object>(),
	listFiles: vi.fn(async () => ({ data: { items: [] } })),
}))

let wrapper: Awaited<ReturnType<typeof mount>> | undefined

afterEach(() => {
	wrapper?.unmount()
	wrapper = undefined
	document.body.innerHTML = ''
})

async function mount(props: Record<string, unknown>) {
	return await mountSuspended(AutomationsTestDialog, { props: { open: true, needsTag: false, busy: false, ...props }, attachTo: document.body })
}

const picker = () => wrapper!.findComponent(USelectMenu as Component) as VueWrapper
const chosen = () => (picker().props() as { modelValue?: string }).modelValue

describe('TestDialog', () => {
	it('forgets the sample email when the trigger starts taking files', async () => {
		wrapper = await mount({ needsFile: false, sampleEmail: true })
		expect(chosen()).toBe('sample')

		await wrapper.setProps({ needsFile: true, sampleEmail: false })
		expect(chosen()).toBeUndefined()
	})

	it('replaces a chosen file with the sample email when the trigger becomes an inbox', async () => {
		wrapper = await mount({ needsFile: true, sampleEmail: false })
		picker().vm.$emit('update:modelValue', 'a-pdf')
		await nextTick()
		expect(chosen()).toBe('a-pdf')

		await wrapper.setProps({ needsFile: false, sampleEmail: true })
		expect(chosen()).toBe('sample')
	})
})
