import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import TimeZoneNotice from '~/components/account/TimeZoneNotice.vue'
import { browserZone, timeZoneList } from './helpers'

const account = { id: 'member', timeZone: null, defaultTimeZone: browserZone === 'UTC' ? 'Europe/London' : 'UTC', timeZoneNoticePending: true }
const listZones = vi.mocked(Api.listTimeZones) as unknown as ReturnType<typeof vi.fn>
const saveZone = vi.mocked(Api.setTimeZone) as unknown as ReturnType<typeof vi.fn>
const getMe = vi.mocked(Api.getMe) as unknown as ReturnType<typeof vi.fn>

beforeEach(() => {
	useState('me').value = { ...account }
	listZones.mockResolvedValue(timeZoneList())
	saveZone.mockResolvedValue({ data: null })
})

afterEach(() => {
	clearNuxtState()
	listZones.mockReset()
	saveZone.mockReset()
})

describe('account time zone notice', () => {
	it('hides a matching suggestion without recording a choice', async () => {
		useState('me').value = { ...account, defaultTimeZone: browserZone }
		const wrapper = await mountSuspended(TimeZoneNotice)
		await vi.waitFor(() => expect(useState('time-zones').value).toBeTruthy())
		expect(wrapper.find('button').exists()).toBe(false)
		expect(saveZone).not.toHaveBeenCalled()
		expect(useState('me').value).toMatchObject({ timeZone: null, timeZoneNoticePending: true })
		wrapper.unmount()
	})

	it.each([
		[`Use ${browserZone}`, browserZone],
		['Keep server default', null],
	] as const)('waits for the user and remembers "%s"', async (label, timeZone) => {
		const wrapper = await mountSuspended(TimeZoneNotice)
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		expect(wrapper.text()).toContain(account.defaultTimeZone)
		expect(saveZone).not.toHaveBeenCalled()
		await wrapper.findAll('button').find(button => button.text() === label)!.trigger('click')
		expect(saveZone).toHaveBeenCalledWith({ body: { timeZone, onlyIfUnset: true } })
		expect(useState('me').value).toEqual({ ...account, timeZone, timeZoneNoticePending: false })
		wrapper.unmount()
	})

	it('leaves the notice pending if the server cannot list zones', async () => {
		listZones.mockRejectedValue(new Error('offline'))
		const wrapper = await mountSuspended(TimeZoneNotice)
		expect(listZones).toHaveBeenCalled()
		expect(wrapper.find('button').exists()).toBe(false)
		expect(saveZone).not.toHaveBeenCalled()
		expect(useState('me').value).toEqual(account)
		wrapper.unmount()
	})

	it('leaves the account unchanged if saving fails', async () => {
		saveZone.mockRejectedValue(new Error('offline'))
		const wrapper = await mountSuspended(TimeZoneNotice)
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		await wrapper.get('button').trigger('click')
		expect(saveZone).toHaveBeenCalled()
		expect(useState('me').value).toEqual(account)
		expect(wrapper.get('button').attributes('disabled')).toBeUndefined()
		wrapper.unmount()
	})

	it('refreshes a choice made elsewhere instead of clearing it from a stale notice', async () => {
		saveZone.mockRejectedValue({ statusCode: 409 })
		const updated = { ...account, timeZone: 'Pacific/Kiritimati', timeZoneNoticePending: false }
		const wrapper = await mountSuspended(TimeZoneNotice)
		await vi.waitFor(() => expect(wrapper.text()).toContain(browserZone))
		getMe.mockResolvedValueOnce({ data: updated })
		await wrapper.findAll('button').find(button => button.text() === 'Keep server default')!.trigger('click')
		await vi.waitFor(() => expect(useState('me').value).toEqual(updated))
		wrapper.unmount()
	})
})
