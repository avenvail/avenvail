import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { AutomationsFieldsDuration } from '#components'

describe('AutomationsFieldsDuration', () => {
	it('starts in days unless the setting names a unit', async () => {
		expect((await mountSuspended(AutomationsFieldsDuration, { props: { modelValue: '' } })).text()).toContain('Days')
		expect((await mountSuspended(AutomationsFieldsDuration, { props: { modelValue: '', defaultUnit: 'seconds' } })).text()).toContain('Seconds')
		expect((await mountSuspended(AutomationsFieldsDuration, { props: { modelValue: '', defaultUnit: 'fortnights' } })).text()).toContain('Days')
	})

	it('keeps the unit of a value it already has', async () => {
		expect((await mountSuspended(AutomationsFieldsDuration, { props: { modelValue: 'PT10M', defaultUnit: 'seconds' } })).text()).toContain('Minutes')
	})
})
