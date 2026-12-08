import { describe, expect, it } from 'vitest'
import { translateProblem } from '~/composables/useApi'

describe('translateProblem', () => {
	it('picks the plural form from a numeric count', () => {
		expect(translateProblem({ code: 'field_values_incompatible', args: { count: 1 } })).toBe('1 file has a value that doesn\'t fit. Clear it to continue.')
		expect(translateProblem({ code: 'field_values_incompatible', args: { count: 3 } })).toBe('3 files have values that don\'t fit. Clear them to continue.')
	})

	it('falls back to the English detail for an unknown code', () => {
		expect(translateProblem({ code: 'nope', detail: 'Server text' })).toBe('Server text')
	})
})
