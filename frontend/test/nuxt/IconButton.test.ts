import type { VNode } from 'vue'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppIconButton, UApp, UDropdownMenu } from '#components'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

async function mount(render: () => VNode) {
	const wrapper = await mountSuspended(defineComponent({ setup: () => () => h(UApp, null, { default: render }) }), { attachTo: document.body, global: { stubs: { UTooltip: false } } })
	mounted.push(wrapper)
	return wrapper
}

async function hover(button: Element) {
	button.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, pointerType: 'mouse' }))
	button.dispatchEvent(new FocusEvent('focus'))
	await vi.waitFor(() => expect(document.body.querySelector('[role="tooltip"]')).not.toBeNull())
	return document.body.querySelector('[role="tooltip"]')!.textContent
}

describe('AppIconButton', () => {
	it('names the button with its label and passes other attributes through', async () => {
		const onClick = vi.fn()
		const wrapper = await mount(() => h(AppIconButton, { 'icon': 'i-lucide-x', 'label': 'Close details', 'data-testid': 'close', onClick }))
		const button = wrapper.find('button')
		expect(button.attributes('aria-label')).toBe('Close details')
		expect(button.attributes('data-testid')).toBe('close')
		expect(button.text()).toBe('')
		await button.trigger('click')
		expect(onClick).toHaveBeenCalledOnce()
	})

	it('shows the label as a tooltip, or the shorter tooltip when given', async () => {
		const plain = await mount(() => h(AppIconButton, { icon: 'i-lucide-copy', label: 'Copy link' }))
		expect(await hover(plain.find('button').element)).toContain('Copy link')
		plain.unmount()
		document.body.innerHTML = ''

		const short = await mount(() => h(AppIconButton, { icon: 'i-lucide-code', label: 'Value mode for Title: Template', tooltip: 'Template' }))
		const button = short.find('button')
		expect(button.attributes('aria-label')).toBe('Value mode for Title: Template')
		expect(await hover(button.element)).toContain('Template')
	})

	it('opens a dropdown menu when used as its trigger', async () => {
		await mount(() => h(UDropdownMenu, { items: [{ label: 'Rename' }] }, { default: () => h(AppIconButton, { icon: 'i-lucide-ellipsis', label: 'More actions' }) }))
		const trigger = document.body.querySelector('button[aria-label="More actions"]')!
		expect(trigger.getAttribute('aria-haspopup')).toBe('menu')
		trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
		await vi.waitFor(() => expect(document.body.querySelector('[role="menuitem"]')?.textContent).toContain('Rename'))
	})
})
