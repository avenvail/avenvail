import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { AutomationsControlConditionTest } from '#components'
import type { HistoryItem, StepDefinition, StepItem } from '~/utils/workflow'

const step: StepDefinition = {
	id: 'check',
	type: 'avenvail.core.condition@1',
	settings: {
		match: 'any',
		rules: [
			{ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: 1000 },
			{ value: { ref: 'steps.ocr.hasText' }, operator: 'equals', operand: true },
			{ value: { ref: 'trigger.file.name' }, operator: 'is-empty' },
		],
	},
}
const testStep = { stepId: 'check', state: 'succeeded' } as StepItem

function history(patch: Partial<HistoryItem>): HistoryItem {
	return {
		stepId: 'check', retryNumber: 0, nodeType: 'avenvail.core.condition@1', pluginRelease: null, state: 'succeeded', port: 'true', attempts: 1,
		settings: { match: 'any', rules: [{ value: 1200, operator: 'gt', operand: 1000 }, { operator: 'equals', operand: true }, { value: 'a.png', operator: 'is-empty' }] },
		outputs: { result: true, conditions: [{ met: true }, { met: false, reason: 'missing' }, { met: false }] },
		errorCode: null, errorMessage: null, log: null, startedAt: null, completedAt: '2026-12-11T00:00:00Z',
		...patch,
	} as HistoryItem
}

async function mount(item: HistoryItem | undefined, definition = step) {
	return mountSuspended(AutomationsControlConditionTest, {
		props: { step: definition, testStep, testHistory: item ? [item] : [], choices: [], sourceLabel: (s: string) => s === 'ocr' ? 'Extract text' : s },
	})
}

describe('ConditionTest', () => {
	it('shows each condition with the values the backend compared and its result', async () => {
		const wrapper = await mount(history({}))
		const rows = [0, 1, 2].map(i => wrapper.get(`[data-testid="condition-result-${i}"]`))
		expect(rows[0]!.text()).toContain('File › Width is greater than 1000')
		expect(rows[0]!.get('[data-testid="condition-actual"]').text()).toBe('1200')
		expect(rows[0]!.get('[data-testid="condition-expected"]').text()).toBe('1000')
		expect(rows[0]!.get('[data-testid="condition-outcome"]').text()).toBe('Met')
		expect(rows[1]!.get('[data-testid="condition-actual"]').text()).toBe('Missing')
		expect(rows[1]!.find('[data-testid="condition-expected"]').exists()).toBe(false)
		expect(rows[1]!.get('[data-testid="condition-outcome"]').text()).toBe('Not met: the value is missing')
		expect(rows[2]!.get('[data-testid="condition-actual"]').text()).toBe('“a.png”')
		expect(rows[2]!.get('[data-testid="condition-outcome"]').text()).toBe('Not met')
		expect(wrapper.text()).toContain('Any condition (OR)')
		expect(wrapper.get('[data-testid="condition-test-branch"]').text()).toBe('True')
	})

	it('tells an evaluation error apart from a condition that was not met', async () => {
		const wrapper = await mount(history({ state: 'failed', port: null, outputs: null, errorCode: 'regex_invalid', errorMessage: 'The pattern isn\'t valid.' }))
		expect(wrapper.get('[data-testid="condition-test-error"]').text()).toBe('The condition couldn\'t be evaluated, so no branch ran.')
		expect(wrapper.find('[data-testid="condition-result-0"]').exists()).toBe(false)
	})

	it('says when the conditions changed after the test, and when the step did not run', async () => {
		const edited = { ...step, settings: { rules: [step.settings.rules as unknown[]][0]!.slice(0, 1) } } as StepDefinition
		expect((await mount(history({}), edited)).text()).toContain('The conditions changed after this test')
		expect((await mount(undefined)).text()).toContain('didn\'t run in the latest test')
	})

	it('notices a condition edited in place and shows each one as it ran, with the match mode it ran with', async () => {
		const rules = step.settings.rules as Record<string, unknown>[]
		const edited = { ...step, settings: { match: 'all', rules: [{ ...rules[0], operator: 'lt' }, ...rules.slice(1)] } } as StepDefinition
		const wrapper = await mount(history({}), edited)
		expect(wrapper.text()).toContain('The conditions changed after this test')
		expect(wrapper.get('[data-testid="condition-result-0"]').text()).toContain('1200 is greater than 1000')
		expect(wrapper.get('[data-testid="condition-result-0"]').get('[data-testid="condition-outcome"]').text()).toBe('Met')
		expect(wrapper.text()).toContain('Any condition (OR)')
	})
})
