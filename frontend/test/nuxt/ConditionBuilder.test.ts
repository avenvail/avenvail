import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { computed, defineComponent, h, provide, ref } from 'vue'
import { AutomationsControlConditionBuilder } from '#components'
import type { ConditionRule } from '~/utils/conditions'
import type { SettingSchema, ValidationIssue, ValueChoice } from '~/utils/workflow'

const operators = ['equals', 'not-equals', 'contains', 'not-contains', 'starts-with', 'ends-with', 'matches', 'gt', 'gte', 'lt', 'lte', 'exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty']
const schema: SettingSchema = {
	'x-type': 'list',
	'maxItems': 20,
	'items': {
		type: 'object',
		properties: {
			value: { 'x-type': 'any', 'x-bindable': true },
			operator: { 'x-type': 'string', 'enum': operators },
			operand: { 'x-type': 'any', 'x-bindable': true },
			caseSensitive: { 'x-type': 'boolean', 'x-advanced': true },
		},
		required: ['operator'],
	},
}
const matchSchema: SettingSchema = { 'x-type': 'string', 'enum': ['all', 'any'] }

const choices: ValueChoice[] = [
	{ path: 'steps.ocr.hasText', type: 'boolean', source: 'ocr', label: 'hasText', title: 'Has text', mayBeMissing: false },
	{ path: 'steps.ocr.text', type: 'string', source: 'ocr', label: 'text', title: 'Text', mayBeMissing: false },
	{ path: 'steps.set.code', type: 'any', source: 'set', label: 'code', title: 'Code', mayBeMissing: false },
	{ path: 'trigger.file', type: 'file', source: 'trigger', label: 'file', mayBeMissing: false, children: [
		{ path: 'trigger.file.width', type: 'number', source: 'trigger', label: 'width', mayBeMissing: false },
		{ path: 'trigger.file.mimeType', type: 'string', source: 'trigger', label: 'mimeType', mayBeMissing: false },
	] },
]

async function mountBuilder(initial: ConditionRule[] | undefined, match?: string, options: { strict?: boolean, issues?: ValidationIssue[] } = {}) {
	const rules = ref<ConditionRule[] | undefined>(initial)
	const matchValue = ref<string | undefined>(match)
	const Host = defineComponent({
		setup() {
			provide('workflow-field', computed(() => ({
				node: undefined,
				stepId: 'check',
				choices,
				issues: options.issues ?? [],
				suggested: new Set<string>(),
				readonly: false,
				bindable: true,
				settings: { rules: rules.value, match: matchValue.value },
				workflowKind: 'library',
				strict: options.strict ?? false,
				sourceLabel: (s: string) => s === 'ocr' ? 'Extract text' : s === 'trigger' ? 'Trigger' : s === 'set' ? 'Set' : s,
				sourceIcon: () => undefined,
				unsuggest: () => {},
				touch: () => {},
				update: () => {},
			})))
			return () => h(AutomationsControlConditionBuilder, {
				'schema': schema,
				'matchSchema': matchSchema,
				'path': '/rules',
				'names': ['rules'],
				'rules': rules.value,
				'match': matchValue.value,
				'onUpdate:rules': (v: ConditionRule[] | undefined) => { rules.value = v },
				'onUpdate:match': (v: string | undefined) => { matchValue.value = v },
			})
		},
	})
	const wrapper = await mountSuspended(Host)
	return { wrapper, rules, match: matchValue }
}

type Wrapper = Awaited<ReturnType<typeof mountBuilder>>['wrapper']
const text = (wrapper: Wrapper, id: string) => wrapper.findAll(`[data-testid="${id}"]`).map(e => e.text())
const operatorSelect = (wrapper: Wrapper, i: number) => wrapper.get(`[data-testid="row-/rules-${i}"]`).findComponent({ name: 'USelect' })
const operatorOptions = (wrapper: Wrapper, i: number) => (operatorSelect(wrapper, i).props('items') as { label: string, value: string }[])
const hasText = { value: { ref: 'steps.ocr.hasText' }, operator: 'equals', operand: true }
const isPdf = { value: { ref: 'trigger.file.mimeType' }, operator: 'equals', operand: 'application/pdf' }

describe('ConditionBuilder', () => {
	it('shows a saved boolean equality as Is true, with a full summary and no comparison value', async () => {
		const { wrapper } = await mountBuilder([hasText])
		expect(text(wrapper, 'rule-label')).toEqual(['Extract text › Has text is true'])
		expect(operatorSelect(wrapper, 0).props('modelValue')).toBe('is-true')
		expect(operatorOptions(wrapper, 0).map(o => o.label)).toEqual(['Is true', 'Is false', 'Exists', 'Does not exist'])
		expect(wrapper.find('[data-testid="setting-/rules/0/operand"]').exists()).toBe(false)
		expect(wrapper.get('[data-testid="value-ref"]').text()).toContain('Extract text › Has text')
		expect(wrapper.get('[data-testid="value-ref-type"]').text()).toBe('Yes or no')
	})

	it('saves Is false as equals false, keeping the stored shape', async () => {
		const { wrapper, rules } = await mountBuilder([hasText])
		operatorSelect(wrapper, 0).vm.$emit('update:modelValue', 'is-false')
		await nextTick()
		expect(rules.value).toEqual([{ value: { ref: 'steps.ocr.hasText' }, operator: 'equals', operand: false }])
		expect(text(wrapper, 'rule-label')).toEqual(['Extract text › Has text is false'])
	})

	it('offers operators for the value type and shows the comparison value only when one is needed', async () => {
		const { wrapper, rules } = await mountBuilder([{ value: { ref: 'trigger.file.width' } }])
		expect(operatorOptions(wrapper, 0).map(o => o.value)).toEqual(['equals', 'not-equals', 'gt', 'gte', 'lt', 'lte', 'exists', 'not-exists'])
		expect(text(wrapper, 'rule-label')).toEqual(['Condition 1'])
		operatorSelect(wrapper, 0).vm.$emit('update:modelValue', 'gte')
		await nextTick()
		expect(wrapper.find('[data-testid="setting-/rules/0/operand"]').exists()).toBe(true)
		rules.value = [{ ...rules.value![0]!, operand: 0 }]
		await nextTick()
		expect(text(wrapper, 'rule-label')).toEqual(['File › Width is greater than or equal to 0'])
		operatorSelect(wrapper, 0).vm.$emit('update:modelValue', 'exists')
		await nextTick()
		expect(rules.value).toEqual([{ value: { ref: 'trigger.file.width' }, operator: 'exists' }])
		expect(wrapper.find('[data-testid="setting-/rules/0/operand"]').exists()).toBe(false)
	})

	it('falls back to every operator for values of unknown type', async () => {
		const { wrapper } = await mountBuilder([{ value: { ref: 'steps.gone.value' }, operator: 'equals', operand: 'x' }])
		expect(operatorOptions(wrapper, 0).map(o => o.value)).toEqual(['is-true', 'is-false', ...operators])
		expect(text(wrapper, 'control-problem').join()).toContain('no longer available')
	})

	it('keeps an operator that no longer fits after the value changes, and says so', async () => {
		const { wrapper, rules } = await mountBuilder([{ value: { ref: 'trigger.file.mimeType' }, operator: 'contains', operand: 'pdf' }])
		rules.value = [{ ...rules.value![0]!, value: { ref: 'trigger.file.width' } }]
		await nextTick()
		expect(rules.value[0]!.operator).toBe('contains')
		expect(operatorSelect(wrapper, 0).props('modelValue')).toBe('contains')
		expect(text(wrapper, 'control-problem').join()).toContain('“Contains” isn\'t meant for number values')
		expect(text(wrapper, 'branch-behavior').join()).toContain('Finish or fix the conditions above')
	})

	it('compares with another workflow value', async () => {
		const { wrapper } = await mountBuilder([{ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: { ref: 'steps.ocr.text' } }])
		expect(text(wrapper, 'rule-label')).toEqual(['File › Width is greater than Extract text › Text'])
		expect(text(wrapper, 'control-problem')).toEqual([])
	})

	it('explains how conditions combine, and updates the separators with the match mode', async () => {
		const three = [hasText, isPdf, { value: { ref: 'trigger.file.width' }, operator: 'gt', operand: 100 }]
		const { wrapper, match } = await mountBuilder(three)
		expect(text(wrapper, 'condition-separator')).toEqual(['AND', 'AND'])
		expect(wrapper.text()).toContain('Every condition must be met.')
		expect(text(wrapper, 'branch-text-true')).toEqual(['Runs when all 3 conditions are met.'])
		expect(text(wrapper, 'branch-text-false')).toEqual(['Runs when one or more conditions are not met.'])
		match.value = 'any'
		await nextTick()
		expect(text(wrapper, 'condition-separator')).toEqual(['OR', 'OR'])
		expect(wrapper.text()).toContain('At least one condition must be met.')
		expect(text(wrapper, 'branch-text-true')).toEqual(['Runs when at least one of the 3 conditions is met.'])
		expect(text(wrapper, 'branch-text-false')).toEqual(['Runs when none of the conditions are met.'])
	})

	it('describes one condition in the branch behavior', async () => {
		const { wrapper } = await mountBuilder([hasText])
		expect(wrapper.find('[data-testid="rules-match"]').exists()).toBe(false)
		expect(text(wrapper, 'branch-true')).toEqual(['True branch'])
		expect(text(wrapper, 'branch-text-true')).toEqual(['Runs when Extract text › Has text is true.'])
		expect(text(wrapper, 'branch-text-false')).toEqual(['Runs when the condition is not met.'])
	})

	it('adds and removes conditions, and shows an empty state', async () => {
		const { wrapper, rules } = await mountBuilder([hasText])
		await wrapper.get('[data-testid="add-row"]').trigger('click')
		expect(rules.value).toEqual([hasText, {}])
		expect(text(wrapper, 'rule-label')).toEqual(['Extract text › Has text is true', 'Condition 2'])
		expect(text(wrapper, 'control-problem')).toEqual([])
		expect(text(wrapper, 'branch-behavior').join()).toContain('Finish or fix the conditions above')
		await wrapper.findAll('[data-testid="rule-remove"]')[0]!.trigger('click')
		await wrapper.get('[data-testid="rule-remove"]').trigger('click')
		expect(rules.value).toEqual([])
		expect(wrapper.find('[data-testid="conditions-empty"]').exists()).toBe(true)
		expect(text(wrapper, 'branches-notice')).toEqual(['Add a condition to choose which branch runs.'])
	})

	it('keeps a typed comparison value as text while typing, and reads true or false once the field is left', async () => {
		const { wrapper, rules } = await mountBuilder([{ value: { ref: 'steps.set.code' }, operator: 'equals' }])
		const input = () => wrapper.get('[data-testid="setting-/rules/0/operand"] input')
		await input().setValue('true')
		expect(rules.value![0]!.operand).toBe('true')
		await input().setValue('true_positive')
		expect(rules.value![0]!.operand).toBe('true_positive')
		await input().setValue('true')
		await input().trigger('blur')
		expect(rules.value![0]).toEqual({ value: { ref: 'steps.set.code' }, operator: 'equals', operand: true })
		expect(text(wrapper, 'rule-label')).toEqual(['Set › Code is true'])
	})

	it('names empty text in the summary and branch behavior', async () => {
		const { wrapper } = await mountBuilder([{ value: '', operator: 'is-empty' }])
		expect(text(wrapper, 'rule-label')).toEqual(['empty text is empty'])
		expect(text(wrapper, 'branch-text-true')).toEqual(['Runs when empty text is empty.'])
	})

	it('stays on Workflow value when a picked comparison value is cleared', async () => {
		const { wrapper, rules } = await mountBuilder([{ value: { ref: 'trigger.file.width' }, operator: 'gt', operand: { ref: 'trigger.file.width' } }])
		const operand = wrapper.get('[data-testid="setting-/rules/0/operand"]')
		await operand.get('[data-testid="value-ref-clear"]').trigger('click')
		expect(rules.value![0]!.operand).toBeUndefined()
		expect(operand.get('[data-testid="value-mode-ref"]').attributes('aria-pressed')).toBe('true')
	})

	it('shows what is missing on an untouched condition only after a publish or test attempt', async () => {
		const { wrapper } = await mountBuilder([{}], undefined, { strict: true })
		expect(text(wrapper, 'control-problem')).toEqual(['Choose a value to check.', 'Choose an operator.'])
	})

	it('treats false, 0 and empty text as set', async () => {
		const { wrapper } = await mountBuilder([
			{ value: false, operator: 'equals', operand: false },
			{ value: { ref: 'trigger.file.width' }, operator: 'equals', operand: 0 },
			{ value: { ref: 'trigger.file.mimeType' }, operator: 'equals', operand: '' },
		])
		expect(text(wrapper, 'control-problem')).toEqual([])
		expect(text(wrapper, 'rule-label')).toEqual(['false is false', 'File › Width equals 0', 'File › Type equals empty text'])
	})
})
