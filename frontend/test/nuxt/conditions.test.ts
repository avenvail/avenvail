import { describe, expect, it } from 'vitest'
import { conditionProblems, conditionValueType, matchCaseApplies, needsOperand, operandType, operatorChoices, operatorFits, shownOperator, withOperator, withoutStaleMatchCase } from '~/utils/conditions'
import type { ValueChoice } from '~/utils/workflow'

const supported = ['equals', 'not-equals', 'contains', 'not-contains', 'starts-with', 'ends-with', 'matches', 'gt', 'gte', 'lt', 'lte', 'exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty']
const choice = (path: string, type: ValueChoice['type']): ValueChoice => ({ path, type, source: 'step', label: path.split('.').pop()!, mayBeMissing: false })
const choices = [choice('steps.ocr.hasText', 'boolean'), choice('trigger.file.width', 'number'), choice('trigger.file.height', 'number'), choice('steps.media.duration', 'duration'), choice('trigger.file.name', 'string'), choice('trigger.file.takenAt', 'date-time'), choice('trigger.file.tags', 'list')]

describe('condition operators', () => {
	it('shows equals true and false as Is true and Is false, without changing what is stored', () => {
		expect(shownOperator({ operator: 'equals', operand: true })).toBe('is-true')
		expect(shownOperator({ operator: 'equals', operand: false })).toBe('is-false')
		expect(shownOperator({ operator: 'equals', operand: 'true' })).toBe('equals')
		expect(shownOperator({ operator: 'not-equals', operand: true })).toBe('not-equals')
		expect(withOperator({ value: { ref: 'steps.ocr.hasText' } }, 'is-false')).toEqual({ value: { ref: 'steps.ocr.hasText' }, operator: 'equals', operand: false })
		expect(withOperator({ value: 1, operator: 'equals', operand: true }, 'exists')).toEqual({ value: 1, operator: 'exists' })
	})

	it('offers operators by the value type', () => {
		expect(operatorChoices({}, 'boolean', supported)).toEqual(['is-true', 'is-false', 'exists', 'not-exists'])
		expect(operatorChoices({}, 'number', supported)).toEqual(['equals', 'not-equals', 'gt', 'gte', 'lt', 'lte', 'exists', 'not-exists'])
		expect(operatorChoices({}, 'string', supported)).toContain('starts-with')
		expect(operatorChoices({}, 'string', supported)).not.toContain('gt')
		expect(operatorChoices({}, 'list', supported)).toEqual(['contains', 'not-contains', 'is-empty', 'is-not-empty', 'exists', 'not-exists'])
		expect(operatorChoices({}, 'date-time', supported).slice(0, 2)).toEqual(['lt', 'gt'])
	})

	it('falls back to every operator when the type is unknown', () => {
		expect(operatorChoices({}, 'any', supported)).toEqual(['is-true', 'is-false', ...supported])
	})

	it('keeps a saved operator the type would not offer, so its meaning shows', () => {
		expect(operatorChoices({ operator: 'not-equals', operand: true }, 'boolean', supported)).toEqual(['is-true', 'is-false', 'exists', 'not-exists', 'not-equals'])
		expect(operatorChoices({ operator: 'contains', operand: 'a' }, 'number', supported).at(-1)).toBe('contains')
		expect(operatorFits('contains', 'number')).toBe(false)
		expect(operatorFits('not-equals', 'boolean')).toBe(true)
	})

	it('hides the comparison value for operators that compare with nothing', () => {
		for (const op of ['is-true', 'is-false', 'exists', 'not-exists', 'is-empty', 'is-not-empty', 'is-null', 'is-not-null']) expect(needsOperand(op)).toBe(false)
		for (const op of ['equals', 'contains', 'gt', 'matches']) expect(needsOperand(op)).toBe(true)
		expect(needsOperand(undefined)).toBe(false)
	})

	it('enters the comparison value as the type it is compared as', () => {
		expect(operandType('number', 'gt')).toBe('number')
		expect(operandType('boolean', 'not-equals')).toBe('boolean')
		expect(operandType('string-list', 'contains')).toBe('string')
		expect(operandType('number', 'contains')).toBe('string')
		expect(operandType('attachment', 'contains')).toBe('string')
		expect(operandType('any', 'equals')).toBe('any')
	})

	it('reads the type of workflow values and fixed values', () => {
		expect(conditionValueType({ ref: 'steps.ocr.hasText' }, choices)).toBe('boolean')
		expect(conditionValueType({ ref: 'steps.gone.value' }, choices)).toBe('any')
		expect(conditionValueType({ template: 'x' }, choices)).toBe('string')
		expect(conditionValueType(0, choices)).toBe('number')
		expect(conditionValueType(false, choices)).toBe('boolean')
		expect(conditionValueType(undefined, choices)).toBe('any')
	})

	it('applies Match case to text comparisons only', () => {
		expect(matchCaseApplies({ operator: 'contains' }, 'string')).toBe(true)
		expect(matchCaseApplies({ operator: 'equals', operand: 'x' }, 'any')).toBe(true)
		expect(matchCaseApplies({ operator: 'equals', operand: 1 }, 'number')).toBe(false)
		expect(matchCaseApplies({ operator: 'equals', operand: true }, 'boolean')).toBe(false)
	})
})

describe('condition problems', () => {
	const problems = (rule: Record<string, unknown>) => conditionProblems(rule, conditionValueType(rule.value, choices), choices).map(p => p.problem)

	it('treats false, 0 and empty text as set values', () => {
		expect(problems({ value: false, operator: 'equals', operand: false })).toEqual([])
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'equals', operand: 0 })).toEqual([])
		expect(problems({ value: { ref: 'trigger.file.name' }, operator: 'equals', operand: '' })).toEqual([])
		expect(problems({ value: '', operator: 'is-empty' })).toEqual([])
	})

	it('names what is missing', () => {
		expect(problems({ operator: 'exists' })).toEqual(['value-missing'])
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'gt' })).toEqual(['operand-missing'])
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: null })).toEqual(['operand-missing'])
	})

	it('flags values from removed steps, unfit operators and mistyped comparison values', () => {
		expect(problems({ value: { ref: 'steps.gone.value' }, operator: 'exists' })).toEqual(['value-unavailable'])
		expect(problems({ value: { ref: 'steps.ocr.hasText' }, operator: 'contains', operand: 'x' })).toEqual(['operator-incompatible'])
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: 'wide' })).toEqual(['operand-number'])
		expect(problems({ value: { ref: 'steps.ocr.hasText' }, operator: 'not-equals', operand: 'true' })).toEqual(['operand-boolean'])
		expect(problems({ value: { ref: 'trigger.file.takenAt' }, operator: 'lt', operand: 'soon' })).toEqual(['operand-date'])
	})

	it('accepts another workflow value as the comparison value', () => {
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: { ref: 'trigger.file.height' } })).toEqual([])
	})

	it('flags a comparison value from a removed step and a missing operator', () => {
		expect(problems({ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: { ref: 'steps.gone.width' } })).toEqual(['operand-unavailable'])
		expect(problems({ value: { ref: 'trigger.file.width' } })).toEqual(['operator-missing'])
	})

	it('only offers equality for durations, which the step cannot order', () => {
		const offered = operatorChoices({ value: { ref: 'steps.media.duration' } }, 'duration', supported)
		expect(offered).toContain('equals')
		expect(offered).not.toContain('gt')
	})

	it('drops Match case once it no longer changes anything', () => {
		expect(withoutStaleMatchCase({ value: 'a', operator: 'equals', operand: true, caseSensitive: true }, 'boolean')).toEqual({ value: 'a', operator: 'equals', operand: true })
		expect(withoutStaleMatchCase({ value: 'a', operator: 'gt', operand: 1, caseSensitive: true }, 'number')).toEqual({ value: 'a', operator: 'gt', operand: 1 })
		const kept = { value: 'a', operator: 'contains', operand: 'b', caseSensitive: true }
		expect(withoutStaleMatchCase(kept, 'string')).toBe(kept)
	})
})
