import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it } from 'vitest'
import { AppConfirmDialog } from '#components'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

async function mount(props: Record<string, unknown> = {}, body?: string) {
	const wrapper = await mountSuspended(AppConfirmDialog, {
		props: { open: true, title: 'Delete report.pdf?', confirmLabel: 'Delete', confirmTestid: 'confirm', ...props },
		slots: body ? { default: () => body } : undefined,
		attachTo: document.body,
	})
	mounted.push(wrapper)
	await nextTick()
	return wrapper
}

function button(text: string) {
	return [...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === text)!
}

describe('AppConfirmDialog', () => {
	it('shows the title, description, body and the confirm label', async () => {
		await mount({ description: 'It moves to the trash.' }, 'Links stop working.')
		const text = document.body.textContent
		expect(text).toContain('Delete report.pdf?')
		expect(text).toContain('It moves to the trash.')
		expect(text).toContain('Links stop working.')
		expect(document.body.querySelector('[data-testid="confirm"]')?.textContent?.trim()).toBe('Delete')
	})

	it('emits confirm and leaves closing to the parent', async () => {
		const wrapper = await mount()
		document.body.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click()
		expect(wrapper.emitted('confirm')).toHaveLength(1)
		expect(wrapper.emitted('update:open')).toBeUndefined()
	})

	it('closes on cancel without confirming', async () => {
		const wrapper = await mount()
		button('Cancel').click()
		expect(wrapper.emitted('update:open')).toEqual([[false]])
		expect(wrapper.emitted('confirm')).toBeUndefined()
	})

	it('shows the confirm button busy or disabled', async () => {
		await mount({ busy: true })
		expect(document.body.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.disabled).toBe(true)
	})

	it('can disable confirming', async () => {
		const wrapper = await mount({ disabled: true })
		const confirm = document.body.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!
		expect(confirm.disabled).toBe(true)
		confirm.click()
		expect(wrapper.emitted('confirm')).toBeUndefined()
	})

	it('confirms in red by default', async () => {
		await mount()
		expect(document.body.querySelector('[data-testid="confirm"]')!.className).toContain('bg-error')
	})

	it('confirms in the primary color when asked', async () => {
		await mount({ color: 'primary' })
		const confirm = document.body.querySelector('[data-testid="confirm"]')!
		expect(confirm.className).toContain('bg-primary')
		expect(confirm.className).not.toContain('bg-error')
	})
})
