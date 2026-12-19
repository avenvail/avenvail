import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AutomationsStepProblemIcon, UApp } from '#components'

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
})

async function mount(issues: ValidationIssue[]) {
	const wrapper = await mountSuspended(defineComponent({ setup: () => () => h(UApp, null, { default: () => h(AutomationsStepProblemIcon, { issues }) }) }), { attachTo: document.body, global: { stubs: { UTooltip: false } } })
	mounted.push(wrapper)
	return wrapper
}

const issue = (severity: 'error' | 'warning', message: string, code = 'x'): ValidationIssue => ({ severity, code, message, stepId: 'a', path: null })
const icon = () => document.body.querySelector<HTMLElement>('[data-testid="step-problem-icon"]')
const listed = () => [...document.body.querySelectorAll('[data-testid="step-problem-list"] li')].map(li => li.textContent?.trim().replace(/^(Error|Warning): /, ''))

describe('AutomationsStepProblemIcon', () => {
	it('shows nothing for a step without problems or with only empty required settings', async () => {
		await mount([issue('error', 'Name is required.', 'setting_required')])
		expect(icon()).toBeNull()
	})

	it('names the counts and lists errors before warnings on keyboard focus', async () => {
		await mount([issue('warning', 'Nothing uses this.'), issue('error', 'That folder no longer exists.'), issue('error', 'Required.', 'setting_required')])
		expect(icon()!.getAttribute('aria-label')).toBe('1 error, 1 warning')
		expect(icon()!.querySelector('.text-error')).not.toBeNull()
		icon()!.focus()
		await vi.waitFor(() => expect(listed()).toEqual(['That folder no longer exists.', 'Nothing uses this.']))
		expect([...document.body.querySelectorAll('[data-testid="step-problem-list"] .sr-only')].map(e => e.textContent)).toEqual(['Error: ', 'Warning: '])
		expect(icon()!.getAttribute('role')).toBe('img')
	})

	it('lists four problems and points to the Problems list for the rest', async () => {
		await mount(Array.from({ length: 6 }, (_, i) => issue('warning', `Warning ${i + 1}`)))
		expect(icon()!.getAttribute('aria-label')).toBe('6 warnings')
		expect(icon()!.querySelector('.text-warning')).not.toBeNull()
		icon()!.dispatchEvent(new PointerEvent('pointermove', { bubbles: true, pointerType: 'mouse' }))
		await vi.waitFor(() => expect(listed()).toEqual(['Warning 1', 'Warning 2', 'Warning 3', 'Warning 4', '2 more in Problems']))
	})
})
