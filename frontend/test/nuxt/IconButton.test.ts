import type { VNode } from 'vue'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AppIconButton, UApp, UDropdownMenu, UFieldGroup, UPopover } from '#components'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

// Real tooltips need UApp's tooltip provider, so these tests turn off the global UTooltip stub.
async function mount(render: () => VNode | VNode[]) {
	const wrapper = await mountSuspended(defineComponent({ setup: () => () => h(UApp, null, { default: render }) }), { attachTo: document.body, global: { stubs: { UTooltip: false } } })
	mounted.push(wrapper)
	return wrapper
}

const tooltip = () => document.body.querySelector('[role="tooltip"]')?.textContent

async function hover(element: Element) {
	element.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, pointerType: 'mouse' }))
	await vi.waitFor(() => expect(tooltip()).toBeTruthy())
	return tooltip()
}

const button = (name: string) => document.body.querySelector<HTMLElement>(`[aria-label="${name}"]`)!

describe('AppIconButton', () => {
	it('names the button with its label and passes other attributes through', async () => {
		const onClick = vi.fn()
		const wrapper = await mount(() => h(AppIconButton, { 'icon': 'i-lucide-x', 'label': 'Close details', 'data-testid': 'close', onClick }))
		const element = wrapper.find('button')
		expect(element.attributes('aria-label')).toBe('Close details')
		expect(element.attributes('data-testid')).toBe('close')
		expect(element.text()).toBe('')
		await element.trigger('click')
		expect(onClick).toHaveBeenCalledOnce()
	})

	it('shows the label as a tooltip on hover, or the shorter tooltip when given', async () => {
		const plain = await mount(() => h(AppIconButton, { icon: 'i-lucide-copy', label: 'Copy link' }))
		expect(await hover(button('Copy link'))).toContain('Copy link')
		plain.unmount()
		document.body.innerHTML = ''

		await mount(() => h(AppIconButton, { icon: 'i-lucide-code', label: 'Value mode for Title: Template', tooltip: 'Template' }))
		expect(await hover(button('Value mode for Title: Template'))).toContain('Template')
		expect(tooltip()).not.toContain('Value mode')
	})

	it('shows the tooltip on keyboard focus without a pointer', async () => {
		await mount(() => h(AppIconButton, { icon: 'i-lucide-download', label: 'Download' }))
		button('Download').focus()
		await vi.waitFor(() => expect(tooltip()).toContain('Download'))
	})

	it('updates the name and the open tooltip when the label changes', async () => {
		const pinned = ref(false)
		await mount(() => h(AppIconButton, { icon: 'i-lucide-pin', label: pinned.value ? 'Unpin panel' : 'Pin panel' }))
		expect(await hover(button('Pin panel'))).toContain('Pin panel')
		pinned.value = true
		await vi.waitFor(() => expect(tooltip()).toContain('Unpin panel'))
		expect(button('Unpin panel').tagName).toBe('BUTTON')
	})

	it('does not act while disabled or loading', async () => {
		const onClick = vi.fn()
		await mount(() => [
			h(AppIconButton, { icon: 'i-lucide-trash-2', label: 'Delete', disabled: true, onClick }),
			h(AppIconButton, { icon: 'i-lucide-refresh-cw', label: 'Reload', loading: true, onClick }),
		])
		for (const name of ['Delete', 'Reload']) {
			expect(button(name).hasAttribute('disabled')).toBe(true)
			button(name).click()
		}
		expect(onClick).not.toHaveBeenCalled()
	})

	it('renders a link with its target and download address', async () => {
		await mount(() => [
			h(AppIconButton, { icon: 'i-lucide-book-open', label: 'Editor docs', to: 'https://docs.example.test/editor', target: '_blank' }),
			h(AppIconButton, { icon: 'i-lucide-download', label: 'Download', to: '/f/a.png?download=1', external: true }),
		])
		const docs = button('Editor docs')
		expect(docs.tagName).toBe('A')
		expect(docs.getAttribute('href')).toBe('https://docs.example.test/editor')
		expect(docs.getAttribute('target')).toBe('_blank')
		expect(button('Download').getAttribute('href')).toBe('/f/a.png?download=1')
	})

	it('opens a dropdown menu when used as its trigger', async () => {
		await mount(() => h(UDropdownMenu, { items: [{ label: 'Rename' }] }, { default: () => h(AppIconButton, { icon: 'i-lucide-ellipsis', label: 'More actions' }) }))
		const trigger = button('More actions')
		expect(trigger.getAttribute('aria-haspopup')).toBe('menu')
		trigger.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
		await vi.waitFor(() => expect(document.body.querySelector('[role="menuitem"]')?.textContent).toContain('Rename'))
	})

	it('opens a popover when used as its trigger', async () => {
		await mount(() => h(UPopover, null, {
			default: () => h(AppIconButton, { icon: 'i-lucide-circle-help', label: 'Help' }),
			content: () => h('p', { 'data-testid': 'help-body' }, 'Step help'),
		}))
		const trigger = button('Help')
		expect(trigger.getAttribute('aria-haspopup')).toBe('dialog')
		trigger.click()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="help-body"]')?.textContent).toBe('Step help'))
		expect(trigger.getAttribute('aria-expanded')).toBe('true')
	})

	it('keeps the joined corners of a button group', async () => {
		await mount(() => h(UFieldGroup, null, {
			default: () => [
				h(AppIconButton, { icon: 'i-lucide-undo-2', label: 'Undo', variant: 'outline' }),
				h(AppIconButton, { icon: 'i-lucide-redo-2', label: 'Redo', variant: 'outline' }),
			],
		}))
		for (const name of ['Undo', 'Redo']) expect(button(name).className).toContain('not-only:first:rounded-e-none')
	})
})
