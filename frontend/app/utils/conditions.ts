/** A condition as the Condition step stores it. "Is true" and "Is false" are stored as equals true or false. */
export interface ConditionRule {
	value?: unknown
	operator?: string
	operand?: unknown
	caseSensitive?: boolean
	[key: string]: unknown
}

export type ConditionProblem = 'value-missing' | 'value-unavailable' | 'operator-missing' | 'operator-incompatible' | 'operand-missing' | 'operand-unavailable' | 'operand-number' | 'operand-boolean' | 'operand-date'

/** Operators that compare the value with nothing else. */
export const unaryOperators = ['exists', 'not-exists', 'is-null', 'is-not-null', 'is-empty', 'is-not-empty'] as const

/** Shown operators that are stored as another operator: "Is true" is equals true. */
export const booleanOperators = ['is-true', 'is-false'] as const

/** Operators that compare text, which "Match case" applies to. */
export const textOperators = ['equals', 'not-equals', 'contains', 'not-contains', 'starts-with', 'ends-with', 'matches']

const presence = ['exists', 'not-exists']
const ordered = ['gt', 'gte', 'lt', 'lte']
const textReading = ['contains', 'not-contains', 'starts-with', 'ends-with', 'matches']

/** The operators offered for a value of each type, in the order they're listed. Types not here get every operator. */
export const operatorsByType: Partial<Record<ValueType, string[]>> = {
	'boolean': ['is-true', 'is-false', ...presence],
	'string': ['equals', 'not-equals', ...textReading, 'is-empty', 'is-not-empty', ...presence],
	'text': [...textReading, 'is-empty', 'is-not-empty', ...presence],
	'attachment': [...textReading, ...presence],
	'working-attachment': [...textReading, ...presence],
	'number': ['equals', 'not-equals', ...ordered, ...presence],
	'date-time': ['lt', 'gt', 'lte', 'gte', 'equals', 'not-equals', ...presence],
	'duration': ['equals', 'not-equals', ...presence],
	'string-list': ['contains', 'not-contains', 'is-empty', 'is-not-empty', ...presence],
	'list': ['contains', 'not-contains', 'is-empty', 'is-not-empty', ...presence],
	'object': presence,
	'folder': presence,
	'file': presence,
	'tag': presence,
	'content': presence,
}

export function needsOperand(operator: string | undefined) {
	return !!operator && !(unaryOperators as readonly string[]).includes(operator) && !(booleanOperators as readonly string[]).includes(operator)
}

/** What a value is: a step output's declared type, or a fixed value's own. Unknown values are 'any'. */
export function conditionValueType(value: unknown, choices: ValueChoice[]): ValueType {
	if (isRefBinding(value)) return findChoice(choices, value.ref)?.type ?? 'any'
	if (isTemplate(value) || typeof value === 'string') return 'string'
	if (typeof value === 'number') return 'number'
	if (typeof value === 'boolean') return 'boolean'
	if (Array.isArray(value)) return 'list'
	return 'any'
}

/** The operator to show: equals true reads "Is true" and equals false "Is false", whatever the value. */
export function shownOperator(rule: ConditionRule): string | undefined {
	if (rule.operator === 'equals' && rule.operand === true) return 'is-true'
	if (rule.operator === 'equals' && rule.operand === false) return 'is-false'
	return rule.operator
}

/** Whether an operator works on values of this type. Unknown types accept every operator. */
export function operatorFits(operator: string, type: ValueType) {
	const list = operatorsByType[type]
	if (!list) return true
	if (list.includes(operator)) return true
	return type === 'boolean' && (operator === 'equals' || operator === 'not-equals')
}

/**
 * The operators to offer: those for the value's type that the step supports, plus the condition's own operator when it
 * isn't one of them, so a saved condition always shows what it does.
 */
export function operatorChoices(rule: ConditionRule, type: ValueType, supported: string[]): string[] {
	const offered = [...booleanOperators, ...supported]
	const list = (operatorsByType[type] ?? (type === 'any' ? [...booleanOperators, ...supported] : supported)).filter(o => offered.includes(o))
	const current = shownOperator(rule)
	return current && !list.includes(current) ? [...list, current] : list
}

/** The condition with another operator chosen. "Is true" and "Is false" set the comparison value they stand for. */
export function withOperator(rule: ConditionRule, operator: string | undefined): ConditionRule {
	const next = { ...rule }
	const was = shownOperator(rule)
	if (operator === 'is-true' || operator === 'is-false') {
		next.operator = 'equals'
		next.operand = operator === 'is-true'
		return next
	}
	if (operator === undefined) delete next.operator
	else next.operator = operator
	if (!needsOperand(operator) || was === 'is-true' || was === 'is-false') delete next.operand
	return next
}

/** The type the comparison value is entered as. */
export function operandType(type: ValueType, operator: string | undefined): ValueType {
	if (textReading.includes(operator ?? '')) return 'string'
	if (type === 'string-list' || type === 'list') return 'string'
	if (type === 'text' || type === 'attachment' || type === 'working-attachment') return 'string'
	return ['number', 'boolean', 'date-time', 'duration', 'string'].includes(type) ? type : 'any'
}

/** The condition without a "Match case" setting that no longer changes anything. */
export function withoutStaleMatchCase(rule: ConditionRule, type: ValueType): ConditionRule {
	if (rule.caseSensitive === undefined || matchCaseApplies(rule, type)) return rule
	const { caseSensitive: _, ...rest } = rule
	return rest
}

/** Whether "Match case" changes anything for this condition. */
export function matchCaseApplies(rule: ConditionRule, type: ValueType) {
	const operator = shownOperator(rule) ?? ''
	return textOperators.includes(operator) && !['number', 'boolean', 'date-time', 'duration'].includes(type)
}

/** What's wrong or missing in a condition, by the setting it's about. Valid values such as false, 0 and '' count as set. */
export function conditionProblems(rule: ConditionRule, type: ValueType, choices: ValueChoice[]): { key: 'value' | 'operator' | 'operand', problem: ConditionProblem }[] {
	const problems: { key: 'value' | 'operator' | 'operand', problem: ConditionProblem }[] = []
	if (rule.value === undefined) problems.push({ key: 'value', problem: 'value-missing' })
	else if (isRefBinding(rule.value) && !findChoice(choices, rule.value.ref)) problems.push({ key: 'value', problem: 'value-unavailable' })
	const operator = shownOperator(rule)
	if (!operator) {
		problems.push({ key: 'operator', problem: 'operator-missing' })
		return problems
	}
	if (!operatorFits(operator, type)) problems.push({ key: 'operator', problem: 'operator-incompatible' })
	if (!needsOperand(operator)) return problems
	const operand = rule.operand
	if (operand === undefined || operand === null) {
		problems.push({ key: 'operand', problem: 'operand-missing' })
		return problems
	}
	if (isRefBinding(operand)) {
		if (!findChoice(choices, operand.ref)) problems.push({ key: 'operand', problem: 'operand-unavailable' })
		return problems
	}
	if (isTemplate(operand)) return problems
	const want = operandType(type, operator)
	if (want === 'number' && typeof operand !== 'number') problems.push({ key: 'operand', problem: 'operand-number' })
	if (want === 'boolean' && typeof operand !== 'boolean') problems.push({ key: 'operand', problem: 'operand-boolean' })
	if (want === 'date-time' && (typeof operand !== 'string' || Number.isNaN(Date.parse(operand)))) problems.push({ key: 'operand', problem: 'operand-date' })
	return problems
}
