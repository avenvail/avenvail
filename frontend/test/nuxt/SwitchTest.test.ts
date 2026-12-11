import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { AutomationsControlSwitchTest } from '#components'
import type { HistoryItem, StepDefinition, StepItem } from '~/utils/workflow'

const cases = [{ port: 'big', value: 2000 }, { port: 'small', value: 100 }, { port: 'tiny', value: 10 }]
const step: StepDefinition = { id: 'route', type: 'avenvail.core.switch@1', settings: { value: { ref: 'trigger.file.width' }, cases } }
const testStep = { stepId: 'route', state: 'succeeded' } as StepItem

function history(patch: Partial<HistoryItem>): HistoryItem {
	return {
		stepId: 'route', retryNumber: 0, nodeType: 'avenvail.core.switch@1', pluginRelease: null, state: 'succeeded', port: 'small', attempts: 1,
		settings: { value: 100, cases },
		outputs: { case: 'small', caseNumber: 2 },
		errorCode: null, errorMessage: null, log: null, startedAt: null, completedAt: '2026-12-11T00:00:00Z',
		...patch,
	} as HistoryItem
}

async function mount(item: HistoryItem | undefined, definition = step) {
	return mountSuspended(AutomationsControlSwitchTest, {
		props: { step: definition, testStep, testHistory: item ? [item] : [], choices: [], sourceLabel: (s: string) => s },
	})
}

const outcomes = (wrapper: Awaited<ReturnType<typeof mount>>) => wrapper.findAll('[data-testid="case-outcome"]').map(e => e.text())

describe('SwitchTest', () => {
	it('shows the evaluated value and which cases matched, missed or were never checked', async () => {
		const wrapper = await mount(history({}))
		expect(wrapper.get('[data-testid="switch-evaluated"]').text()).toBe('100')
		expect(wrapper.get('[data-testid="switch-evaluated-type"]').text()).toBe('Number')
		expect(outcomes(wrapper)).toEqual(['Not matched', 'Matched', 'Not evaluated'])
		expect(wrapper.get('[data-testid="case-result-1"]').text()).toContain('Routes to small when the value equals 100.')
		expect(wrapper.get('[data-testid="switch-test-branch"]').text()).toBe('small')
		expect(wrapper.find('[data-testid="switch-fallback-used"]').exists()).toBe(false)
	})

	it('says when the fallback ran because no case matched, including for a missing value', async () => {
		const wrapper = await mount(history({ port: 'default', settings: { cases }, outputs: { case: 'default', caseNumber: null } }))
		expect(wrapper.get('[data-testid="switch-evaluated"]').text()).toBe('Missing')
		expect(outcomes(wrapper)).toEqual(['Not matched', 'Not matched', 'Not matched'])
		expect(wrapper.get('[data-testid="switch-fallback-used"]').text()).toBe('No case matched, so the Otherwise branch ran.')
		expect(wrapper.get('[data-testid="switch-test-branch"]').text()).toBe('Otherwise')
	})

	it('tells a failed evaluation apart, and warns when the cases changed after the test', async () => {
		const failed = await mount(history({ state: 'failed', port: null, errorMessage: 'Boom' }))
		expect(failed.get('[data-testid="switch-test-error"]').text()).toBe('The switch couldn\'t be evaluated, so no branch ran.')
		const changed = await mount(history({}), { ...step, settings: { ...step.settings, cases: [...cases, { port: 'x', value: 1 }] } })
		expect(changed.text()).toContain('The switch changed after this test.')
	})

	it('only reports the fallback when no case matched, even for a case named default', async () => {
		const wrapper = await mount(history({ port: 'default', outputs: { case: 'default', caseNumber: 1 } }))
		expect(outcomes(wrapper)).toEqual(['Matched', 'Not evaluated', 'Not evaluated'])
		expect(wrapper.find('[data-testid="switch-fallback-used"]').exists()).toBe(false)
	})

	it('asks for a new test when the run did not record which case matched', async () => {
		const wrapper = await mount(history({ outputs: { case: 'small' } }))
		expect(wrapper.get('[data-testid="switch-test-no-details"]').text()).toContain('didn\'t record which case matched')
		expect(wrapper.find('[data-testid="case-outcome"]').exists()).toBe(false)
		expect(wrapper.get('[data-testid="switch-test-branch"]').text()).toBe('small')
	})

	it('notices a changed fixed value or Match case, and names the type the value is declared as', async () => {
		const fixed = await mount(history({}), { ...step, settings: { ...step.settings, value: 200 } })
		expect(fixed.text()).toContain('The switch changed after this test.')
		const strict = await mount(history({}), { ...step, settings: { ...step.settings, caseSensitive: true } })
		expect(strict.text()).toContain('The switch changed after this test.')
		const dated = await mountSuspended(AutomationsControlSwitchTest, {
			props: {
				step: { ...step, settings: { value: { ref: 'trigger.file.takenAt' }, cases: [{ port: 'old', value: '2020-01-01T00:00:00Z' }] } },
				testStep,
				testHistory: [history({ settings: { value: '2026-12-11T00:00:00Z', cases: [{ port: 'old', value: '2020-01-01T00:00:00Z' }] }, port: 'default', outputs: { case: 'default', caseNumber: null } })],
				choices: [{ path: 'trigger.file.takenAt', type: 'date-time', source: 'trigger', label: 'takenAt', mayBeMissing: true }],
				sourceLabel: (s: string) => s,
			},
		})
		expect(dated.get('[data-testid="switch-evaluated-type"]').text()).toBe('Date')
	})
})
