import { describe, expect, it } from 'vitest'

describe('searchWords', () => {
	it('keeps the words and phrases a file must have', () => {
		expect(searchWords('invoice "north street" 2026')).toEqual(['invoice', 'north street', '2026'])
	})

	it('leaves out filters and left-out terms', () => {
		expect(searchWords('invoice type:image -draft tag:"tax 2026" -"old copy" size>1mb')).toEqual(['invoice'])
		expect(hasSearchWords('type:image -draft')).toBe(false)
	})

	it('reads escaped quotes in a phrase', () => {
		expect(searchWords('"say \\"hi\\""')).toEqual(['say "hi"'])
	})
})
