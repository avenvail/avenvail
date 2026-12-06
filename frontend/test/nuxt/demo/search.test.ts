import { describe, expect, it } from 'vitest'
import { search, sortResults } from '../../../demo/mock/search'
import { demoStore } from './helpers'

const names = (results: ReturnType<typeof search>) => results.map(r => r.file.detail.name)

describe('demo search', () => {
	it('filters by tag and type', () => {
		const store = demoStore()
		expect(names(search(store, store.liveFiles(), 'tag:receipts')).sort()).toEqual(['receipt-greenway-hardware.png', 'receipt-hearth-bakery.png', 'receipt-north-street-market.png'])
		expect(names(search(store, store.liveFiles(), 'type:document')).sort()).toEqual(['Dishwasher manual.pdf', 'Garden plan 2027.pdf'])
		expect(names(search(store, store.liveFiles(), 'tag:dogs -tag:coast'))).toEqual(['Dog on the pier.jpg'])
	})

	it('finds words in file text and ranks name matches first', () => {
		const store = demoStore()
		const results = sortResults(search(store, store.liveFiles(), 'sourdough'), 'best')
		expect(names(results)[0]).toBe('Sourdough schedule.md')
	})

	it('refuses filters it cannot apply', () => {
		const store = demoStore()
		expect(() => search(store, store.liveFiles(), 'type:pdf')).toThrow(/isn't a file type/)
		expect(() => search(store, store.liveFiles(), 'tag:nonexistent')).toThrow(/No tag/)
	})
})
