import { afterEach, describe, expect, it } from 'vitest'
import { withSetup } from './helpers'

afterEach(() => {
	clearNuxtState()
	localStorage.clear()
})

async function filters(userId = 'u1') {
	useState<Me | null>('me').value = { id: userId, name: 'Sam', role: 'member', timeZone: null, defaultTimeZone: 'UTC', timeZoneNoticePending: false }
	return (await withSetup(() => useNodePickerFilters())).result
}

describe('useNodePickerFilters', () => {
	it('keeps the checkbox and the availability choice in one state', async () => {
		const f = await filters()
		f.restore()
		expect(f.filters.value.availability).toBe('all')
		f.ready.value = true
		expect(f.filters.value.availability).toBe('ready')
		f.setAvailability('setup')
		expect(f.ready.value).toBe(false)
		f.setAvailability('ready')
		expect(f.ready.value).toBe(true)
		f.ready.value = false
		expect(f.filters.value.availability).toBe('all')
	})

	it('remembers Ready to use per user, but not Requires setup or integrations', async () => {
		const f = await filters()
		f.ready.value = true
		f.setIntegrations(['avenvail.discord.webhook'])
		f.restore()
		expect(f.filters.value).toEqual({ availability: 'ready', integrations: [] })
		f.setAvailability('setup')
		f.restore()
		expect(f.filters.value.availability).toBe('ready')
		clearNuxtState()
		const other = await filters('u2')
		other.restore()
		expect(other.filters.value.availability).toBe('all')
	})

	it('keeps the remembered choice when the Requires setup chip is removed', async () => {
		const f = await filters()
		f.ready.value = true
		f.setAvailability('setup')
		f.clearSetup()
		expect(f.filters.value.availability).toBe('all')
		f.restore()
		expect(f.filters.value.availability).toBe('ready')
	})

	it('counts integrations and Requires setup, not Ready to use', async () => {
		const f = await filters()
		f.ready.value = true
		expect(f.count.value).toBe(0)
		f.setIntegrations(['a', 'b'])
		expect(f.count.value).toBe(2)
		f.setAvailability('setup')
		expect(f.count.value).toBe(3)
		f.removeIntegration('a')
		expect(f.filters.value.integrations).toEqual(['b'])
		f.clear()
		expect(f.filters.value).toEqual({ availability: 'all', integrations: [] })
		expect(f.active.value).toBe(false)
	})
})
