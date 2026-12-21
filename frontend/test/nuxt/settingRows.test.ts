import { describe, expect, it } from 'vitest'
import { settingRows } from '~/utils/settingRows'
import type { SettingSchema } from '~/utils/workflow'

type Entry = [string, SettingSchema]

const half: SettingSchema = { 'x-type': 'string', 'x-span': 'half' }
const full: SettingSchema = { 'x-type': 'string' }

function rows(entries: Entry[], hidden: string[] = []) {
	return settingRows(entries, ([, schema]) => schema, ([key]) => !hidden.includes(key))
		.map(row => row.items.map(([key]) => key).join('+'))
}

describe('settingRows', () => {
	it('gives every setting a full row by default', () => {
		expect(rows([['a', full], ['b', full]])).toEqual(['a', 'b'])
	})

	it('pairs half-width settings in declaration order', () => {
		expect(rows([['a', half], ['b', half], ['c', half], ['d', half], ['e', full]])).toEqual(['a+b', 'c+d', 'e'])
	})

	it('gives a half-width setting without a half-width neighbour the whole row', () => {
		expect(rows([['a', half], ['b', full], ['c', half], ['d', half], ['e', half]])).toEqual(['a', 'b', 'c+d', 'e'])
	})

	it('marks paired rows', () => {
		const result = settingRows<Entry>([['a', half], ['b', half], ['c', full]], ([, s]) => s, () => true)
		expect(result.map(r => r.paired)).toEqual([true, false])
	})

	it('doesn\'t pair settings that a hidden setting separates', () => {
		expect(rows([['a', half], ['b', full], ['c', half]], ['b'])).toEqual(['a', 'c'])
	})

	it('lets a half-width setting take the row when its partner is hidden', () => {
		expect(rows([['a', half], ['b', half], ['c', half], ['d', half]], ['b'])).toEqual(['a', 'c+d'])
		expect(rows([['a', half], ['b', half]], ['a', 'b'])).toEqual([])
	})

	it('names a row by its first declared setting, shown or not, so the other setting keeps its row', () => {
		const declared: Entry[] = [['a', half], ['b', half]]
		const first = (hidden: string[]) => settingRows(declared, ([, s]) => s, ([key]) => !hidden.includes(key)).map(r => r.first[0])
		expect(first([])).toEqual(['a'])
		expect(first(['a'])).toEqual(['a'])
	})
})
