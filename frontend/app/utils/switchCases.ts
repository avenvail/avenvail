/** A case as the Switch step stores it: the branch to run and the value that sends the run there. */
export interface SwitchCase {
	port?: string
	value?: unknown
	[key: string]: unknown
}

export type CaseProblem = 'branch-missing' | 'branch-invalid' | 'branch-reserved' | 'value-missing' | 'value-unavailable' | 'value-number' | 'value-boolean' | 'value-date' | 'value-unreachable'

/** Branch names the Switch step keeps for itself. */
export const reservedBranches = ['default', 'error']

const branchPattern = /^[a-z0-9][a-z0-9-]{0,39}$/
const separators = /[\s_.]+/g
const invalid = /[^a-z0-9-]/g
const dashes = /-{2,}/g
const leading = /^-+/
const trailing = /-+$/

/** A branch name as the step stores it: lowercase letters, digits and dashes, at most 40 characters. */
export function branchSlug(text: string) {
	return text.normalize('NFKD').toLowerCase().replace(separators, '-').replace(invalid, '').replace(dashes, '-').replace(leading, '').slice(0, 40)
}

/** The branch name to keep once the person finishes typing, without trailing dashes. */
export function finishBranch(text: string) {
	return branchSlug(text).replace(trailing, '')
}

/**
 * How the step compares a case's value, so two cases that always match the same values have the same key: numbers and
 * text compare as text, true and false only equal themselves, and text ignores case unless Match case is on. Values
 * that come from the run have no key.
 */
export function caseValueKey(value: unknown, caseSensitive: boolean): string | undefined {
	if (typeof value === 'boolean') return `b:${value}`
	if (typeof value === 'number') return `t:${value}`
	if (typeof value === 'string') return `t:${caseSensitive ? value : value.toLowerCase()}`
	return undefined
}

/** The type a case's value is entered as, from the type of the value the step evaluates. */
export function caseInputType(type: ValueType): ValueType {
	return ['number', 'boolean', 'date-time'].includes(type) ? type : type === 'any' ? 'any' : 'string'
}

/** The number of the earlier case that matches the same values, so this one never runs. */
export function shadowedBy(cases: SwitchCase[], index: number, caseSensitive: boolean) {
	const key = caseValueKey(cases[index]?.value, caseSensitive)
	if (key === undefined) return undefined
	const found = cases.slice(0, index).findIndex(c => caseValueKey(c.value, caseSensitive) === key)
	return found < 0 ? undefined : found + 1
}

/** What's wrong or missing in a case, by the setting it's about. Valid values such as false, 0 and '' count as set. */
export function caseProblems(cases: SwitchCase[], index: number, type: ValueType, caseSensitive: boolean, choices: ValueChoice[]) {
	const problems: { key: 'port' | 'value', problem: CaseProblem, n?: number }[] = []
	const c = cases[index] ?? {}
	const port = c.port ?? ''
	if (!port) problems.push({ key: 'port', problem: 'branch-missing' })
	else if (reservedBranches.includes(port)) problems.push({ key: 'port', problem: 'branch-reserved' })
	else if (!branchPattern.test(port)) problems.push({ key: 'port', problem: 'branch-invalid' })
	const value = c.value
	if (value === undefined || value === null) {
		problems.push({ key: 'value', problem: 'value-missing' })
		return problems
	}
	if (isRefBinding(value)) {
		if (!findChoice(choices, value.ref)) problems.push({ key: 'value', problem: 'value-unavailable' })
		return problems
	}
	if (type === 'number' && typeof value !== 'number') problems.push({ key: 'value', problem: 'value-number' })
	if (type === 'boolean' && typeof value !== 'boolean') problems.push({ key: 'value', problem: 'value-boolean' })
	if (type === 'date-time' && (typeof value !== 'string' || Number.isNaN(Date.parse(value)))) problems.push({ key: 'value', problem: 'value-date' })
	const n = shadowedBy(cases, index, caseSensitive)
	if (n !== undefined) problems.push({ key: 'value', problem: 'value-unreachable', n })
	return problems
}

/** The case's branches in the order they first appear, each with the cases that run it. */
export function switchBranches(cases: SwitchCase[]) {
	const branches = new Map<string, number[]>()
	cases.forEach((c, i) => {
		const port = c.port ?? ''
		if (!port || reservedBranches.includes(port)) return
		branches.set(port, [...branches.get(port) ?? [], i])
	})
	return [...branches].map(([port, indexes]) => ({ port, indexes }))
}

/**
 * The workflow's connections after a case's branch is renamed: connections from the old branch follow it, unless
 * another case still runs the old branch. A connection the new branch already has isn't added twice.
 */
export function renameBranchEdges<E extends { from: string, port?: string, to: string }>(edges: E[], stepId: string, from: string, to: string, stillUsed: boolean): E[] {
	if (!from || !to || from === to || stillUsed) return edges
	const result: E[] = []
	for (const e of edges) {
		const next = e.from === stepId && e.port === from ? { ...e, port: to } : e
		if (next.from === stepId && next.port === to && result.some(r => r.from === stepId && r.port === to && r.to === next.to)) continue
		result.push(next)
	}
	return result
}
