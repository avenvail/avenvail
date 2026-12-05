import { describe, expect, it } from 'vitest'
import { matchByName, normalizeText } from '~/utils/textMatch'

const names = (items: { name: string }[]) => items.map(i => i.name)
const items = (...list: string[]) => list.map(name => ({ name }))

describe('matchByName', () => {
	it('ranks exact, prefix, word start, then anywhere', () => {
		const list = items('Receipts archive', 'OCR receipts', 'Unreceipted', 'Receipts', 'Photos')
		expect(names(matchByName(list, 'receipts', i => i.name, 10))).toEqual(['Receipts', 'Receipts archive', 'OCR receipts'])
		expect(names(matchByName(list, 'ceipt', i => i.name, 10))).toEqual(['OCR receipts', 'Receipts', 'Receipts archive', 'Unreceipted'])
	})

	it('ignores case, accents and extra spaces', () => {
		expect(normalizeText('  Café   Menu ')).toBe('cafe menu')
		expect(names(matchByName(items('Café menu'), 'CAFE  m', i => i.name, 5))).toEqual(['Café menu'])
	})

	it('matches every word of the query against word starts', () => {
		expect(names(matchByName(items('Tag screenshots with AI', 'Screenshots'), 'ai screen', i => i.name, 5))).toEqual(['Tag screenshots with AI'])
		expect(matchByName(items('Tag screenshots'), 'ai screen', i => i.name, 5)).toEqual([])
	})

	it('ranks matches on other names below every name match', () => {
		const list = [{ name: 'Home server', type: 'Ollama' }, { name: 'Ollama local', type: 'OpenAI compatible' }]
		expect(names(matchByName(list, 'ollama', i => i.name, 5, i => [i.type]))).toEqual(['Ollama local', 'Home server'])
	})

	it('limits the results and returns nothing for a blank query', () => {
		expect(matchByName(items('a1', 'a2', 'a3'), 'a', i => i.name, 2)).toHaveLength(2)
		expect(matchByName(items('a1'), '  ', i => i.name, 2)).toEqual([])
	})
})
