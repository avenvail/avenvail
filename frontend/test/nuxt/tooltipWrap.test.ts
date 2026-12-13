import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { UApp, UTooltip } from '#components'

afterEach(() => {
	document.body.innerHTML = ''
})

describe('Tooltips', () => {
	it('wrap long text instead of cutting it off', async () => {
		const help = 'When the file already has a transcript made the same way, use it instead of transcribing again. Corrections made to it are kept.'
		const wrapper = await mountSuspended(defineComponent({
			setup: () => () => h(UApp, null, { default: () => h(UTooltip, { text: help, open: true }, () => h('button', 'Help')) }),
		}), { attachTo: document.body, global: { stubs: { UTooltip: false } } })
		await vi.waitFor(() => expect([...document.body.querySelectorAll('span')].some(s => s.textContent === help)).toBe(true))
		const text = [...document.body.querySelectorAll('span')].find(s => s.textContent === help)!
		expect(text.className.split(' ')).toEqual(expect.arrayContaining(['whitespace-normal!', 'overflow-visible!']))
		expect(text.parentElement!.className.split(' ')).toContain('h-auto!')
		wrapper.unmount()
	})
})
