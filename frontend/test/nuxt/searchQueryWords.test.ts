import { describe, expect, it } from 'vitest'

describe('searchQueryWords', () => {
	it('keeps the words and phrases a file must have', () => {
		expect(searchQueryWords('invoice "north street" 2026')).toEqual(['invoice', 'north street', '2026'])
	})

	it('leaves out filters and left-out terms', () => {
		expect(searchQueryWords('invoice type:image -draft tag:"tax 2026" -"old copy" size>1mb')).toEqual(['invoice'])
		expect(hasSearchWords('type:image -draft')).toBe(false)
	})

	it('reads escaped quotes in a phrase', () => {
		expect(searchQueryWords('"say \\"hi\\""')).toEqual(['say "hi"'])
	})

	it('keeps an escaped quote at the end of an unclosed phrase', () => {
		expect(searchQueryWords('"hello\\"')).toEqual(['hello"'])
	})
})
