import { describe, expect, it } from 'vitest'
import { branchSlug, finishBranch, caseInputType, caseProblems, caseValueKey, renameBranchEdges, shadowedBy, switchBranches } from '~/utils/switchCases'
import type { SwitchCase } from '~/utils/switchCases'
import type { ValueChoice } from '~/utils/workflow'

const choices: ValueChoice[] = [{ path: 'trigger.file.width', type: 'number', source: 'trigger', label: 'width', mayBeMissing: false }]

describe('switch cases', () => {
	it('turns a typed branch name into one the step accepts', () => {
		expect(branchSlug('Receipts')).toBe('receipts')
		expect(branchSlug('  Big files_2025 ')).toBe('big-files-2025-')
		expect(branchSlug('--Café!')).toBe('cafe')
		expect(branchSlug('x'.repeat(50))).toHaveLength(40)
		expect(finishBranch('Big files ')).toBe('big-files')
	})

	it('compares values the way the step does', () => {
		expect(caseValueKey(100, false)).toBe(caseValueKey('100', false))
		expect(caseValueKey(true, false)).not.toBe(caseValueKey('true', false))
		expect(caseValueKey('PDF', false)).toBe(caseValueKey('pdf', false))
		expect(caseValueKey('PDF', true)).not.toBe(caseValueKey('pdf', true))
		expect(caseValueKey({ ref: 'x' }, false)).toBeUndefined()
	})

	it('finds cases an earlier case already matches', () => {
		const cases = [{ port: 'a', value: 'pdf' }, { port: 'b', value: 'PDF' }, { port: 'c', value: 'png' }]
		expect(shadowedBy(cases, 1, false)).toBe(1)
		expect(shadowedBy(cases, 1, true)).toBeUndefined()
		expect(shadowedBy(cases, 2, false)).toBeUndefined()
	})

	it('reports missing, reserved and mistyped cases but accepts false, 0 and empty text', () => {
		const problems = (c: SwitchCase, type = 'string' as const) => caseProblems([c], 0, type, false, choices).map(p => p.problem)
		expect(problems({})).toEqual(['branch-missing', 'value-missing'])
		expect(problems({ port: 'default', value: 'x' })).toEqual(['branch-reserved'])
		expect(problems({ port: 'Bad name', value: 'x' })).toEqual(['branch-invalid'])
		expect(caseProblems([{ port: 'a', value: '5' }], 0, 'number', false, choices).map(p => p.problem)).toEqual(['value-number'])
		expect(caseProblems([{ port: 'a', value: 'true' }], 0, 'boolean', false, choices).map(p => p.problem)).toEqual(['value-boolean'])
		expect(caseProblems([{ port: 'a', value: false }], 0, 'boolean', false, choices)).toEqual([])
		expect(caseProblems([{ port: 'a', value: 0 }], 0, 'number', false, choices)).toEqual([])
		expect(problems({ port: 'a', value: '' })).toEqual([])
		expect(caseProblems([{ port: 'a', value: 1 }, { port: 'b', value: '1' }], 1, 'any', false, choices)).toEqual([{ key: 'value', problem: 'value-unreachable', n: 1 }])
	})

	it('enters case values as the evaluated value type', () => {
		expect(caseInputType('boolean')).toBe('boolean')
		expect(caseInputType('number')).toBe('number')
		expect(caseInputType('text')).toBe('string')
		expect(caseInputType('any')).toBe('any')
	})

	it('groups cases that share a branch', () => {
		expect(switchBranches([{ port: 'docs', value: 'pdf' }, { port: 'images', value: 'png' }, { port: 'docs', value: 'docx' }, { port: 'default', value: 'x' }, {}]))
			.toEqual([{ port: 'docs', indexes: [0, 2] }, { port: 'images', indexes: [1] }])
	})

	it('moves connections to a renamed branch without touching other steps or duplicating', () => {
		const edges = [
			{ from: 'trigger', to: 'sw' },
			{ from: 'sw', port: 'receipt', to: 'a' },
			{ from: 'sw', port: 'invoice', to: 'a' },
			{ from: 'other', port: 'receipt', to: 'b' },
		]
		expect(renameBranchEdges(edges, 'sw', 'receipt', 'receipts', false)).toEqual([
			{ from: 'trigger', to: 'sw' },
			{ from: 'sw', port: 'receipts', to: 'a' },
			{ from: 'sw', port: 'invoice', to: 'a' },
			{ from: 'other', port: 'receipt', to: 'b' },
		])
		expect(renameBranchEdges(edges, 'sw', 'receipt', 'invoice', false)).toEqual([
			{ from: 'trigger', to: 'sw' },
			{ from: 'sw', port: 'invoice', to: 'a' },
			{ from: 'other', port: 'receipt', to: 'b' },
		])
		expect(renameBranchEdges(edges, 'sw', 'receipt', 'receipts', true)).toBe(edges)
	})
})
