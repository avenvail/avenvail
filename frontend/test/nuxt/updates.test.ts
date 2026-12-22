import type { Component } from 'vue'
import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { vi } from 'vitest'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import AppUpdateCheckNotice from '~/components/app/AppUpdateCheckNotice.vue'
import AppUpdateNotice from '~/components/app/AppUpdateNotice.vue'
import UpdateCheck from '~/components/settings/UpdateCheck.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getStatus = Api.getUpdateStatus as unknown as Fn
const setCheck = Api.setUpdateCheck as unknown as Fn
const dismissUpdate = Api.dismissUpdate as unknown as Fn

const available = { version: '1.3.0', releaseUrl: 'https://github.com/avenvail/avenvail/releases/tag/v1.3.0', dismissed: false }

function status(overrides: Partial<Api.UpdateStatus> = {}): Api.UpdateStatus {
	return { enabled: true, canChange: true, noticePending: false, checkedAt: '2026-12-22T10:00:00Z', available, ...overrides }
}

const mounted: { unmount: () => void }[] = []

async function mount(component: Component, props: Record<string, unknown> = {}) {
	const wrapper = await mountSuspended(component, { props })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

beforeEach(() => {
	useState<unknown>('me').value = { role: 'admin' }
})

afterEach(() => {
	mounted.splice(0).forEach(w => w.unmount())
	getStatus.mockReset()
	setCheck.mockReset()
	dismissUpdate.mockReset()
	clearNuxtState(['me', 'update-status', 'update-status-loaded', 'update-status-run'])
})

describe('update notice', () => {
	it('links to the release notes, expanded and collapsed', async () => {
		getStatus.mockResolvedValue({ data: status() })
		const expanded = await mount(AppUpdateNotice)
		expect(expanded.text()).toContain('Update available')
		expect(expanded.find('a').attributes('aria-label')).toContain('1.3.0')
		expect(expanded.find('a').attributes('href')).toBe(available.releaseUrl)
		const collapsed = await mount(AppUpdateNotice, { collapsed: true })
		expect(collapsed.find('a').attributes('aria-label')).toBe('Update available: Avenvail 1.3.0')
		expect(getStatus).toHaveBeenCalledTimes(1)
	})

	it('goes away when dismissed', async () => {
		getStatus.mockResolvedValue({ data: status() })
		dismissUpdate.mockResolvedValue({ data: undefined })
		const wrapper = await mount(AppUpdateNotice)
		await wrapper.find('[data-testid="update-dismiss"]').trigger('click')
		await flushPromises()
		expect(dismissUpdate).toHaveBeenCalledWith({ body: { version: '1.3.0' } })
		expect(wrapper.find('[data-testid="update-notice"]').exists()).toBe(false)
	})

	it('shows nothing when up to date, dismissed or unreachable', async () => {
		for (const answer of [status({ available: null }), status({ available: { ...available, dismissed: true } }), null]) {
			if (answer) getStatus.mockResolvedValue({ data: answer })
			else getStatus.mockRejectedValue(new Error('offline'))
			const wrapper = await mount(AppUpdateNotice)
			expect(wrapper.find('[data-testid="update-notice"]').exists()).toBe(false)
			wrapper.unmount()
			mounted.pop()
			clearNuxtState(['update-status', 'update-status-loaded', 'update-status-run'])
		}
	})

	it('never asks for members', async () => {
		useState<unknown>('me').value = { role: 'member' }
		await mount(AppUpdateNotice)
		const about = await mount(UpdateCheck)
		expect(getStatus).not.toHaveBeenCalled()
		expect(about.find('[data-testid="update-check"]').exists()).toBe(false)
	})
})

describe('update check setting', () => {
	it('keeps a dismissed release in About and can be turned off', async () => {
		getStatus.mockResolvedValue({ data: status({ available: { ...available, dismissed: true } }) })
		setCheck.mockResolvedValue({ data: status({ enabled: false, checkedAt: null, available: null }) })
		const wrapper = await mount(UpdateCheck)
		expect(wrapper.find('[data-testid="update-available"]').text()).toContain('1.3.0')
		expect(wrapper.find('[data-testid="update-check-state"]').text()).toContain('Last checked')

		await wrapper.find('[data-testid="update-check-enabled"]').trigger('click')
		await flushPromises()
		expect(setCheck).toHaveBeenCalledWith({ body: { enabled: false } })
		expect(wrapper.find('[data-testid="update-available"]').exists()).toBe(false)
		expect(wrapper.find('[data-testid="update-check-state"]').text()).toContain('doesn\'t contact GitHub')
	})

	it('can\'t be changed when the configuration turned it off', async () => {
		getStatus.mockResolvedValue({ data: status({ enabled: false, canChange: false, checkedAt: null, available: null }) })
		const wrapper = await mount(UpdateCheck)
		expect(wrapper.find('[data-testid="update-check-enabled"]').attributes('disabled')).toBeDefined()
		expect(wrapper.find('[data-testid="update-check-state"]').text()).toContain('configuration')
	})
})

describe('one-time notice about the check', () => {
	it.each([['update-intro-keep', true], ['update-intro-off', false]] as const)('is answered with %s', async (button, enabled) => {
		getStatus.mockResolvedValue({ data: status({ noticePending: true, checkedAt: null, available: null }) })
		setCheck.mockResolvedValue({ data: status({ enabled, available: null }) })
		const wrapper = await mount(AppUpdateCheckNotice)
		expect(wrapper.text()).toContain('Nothing has run yet')
		expect(setCheck).not.toHaveBeenCalled()
		await wrapper.find(`[data-testid="${button}"]`).trigger('click')
		await flushPromises()
		expect(setCheck).toHaveBeenCalledWith({ body: { enabled } })
		expect(wrapper.find('[data-testid="update-intro"]').exists()).toBe(false)
	})

	it('doesn\'t come back once answered, and never shows to members', async () => {
		getStatus.mockResolvedValue({ data: status() })
		expect((await mount(AppUpdateCheckNotice)).find('[data-testid="update-intro"]').exists()).toBe(false)
		clearNuxtState(['update-status', 'update-status-loaded', 'update-status-run'])
		getStatus.mockClear()
		useState<unknown>('me').value = { role: 'member' }
		await mount(AppUpdateCheckNotice)
		expect(getStatus).not.toHaveBeenCalled()
	})
})
