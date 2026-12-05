import { describe, expect, it } from 'vitest'
import { navDestination, navSections } from '~/utils/nav'

describe('navDestination', () => {
	it('marks Files only on the library root', () => {
		expect(navDestination('/')).toBe('files')
		expect(navDestination('/login')).toBeNull()
	})

	it('keeps workflow pages, editors and runs under Workflows', () => {
		expect(navDestination('/automations')).toBe('workflows')
		expect(navDestination('/automations/0b6f4c1e-2a7f-4b8e-9d55-0d1f6f0a9c11')).toBe('workflows')
		expect(navDestination('/automations/runs/0b6f4c1e-2a7f-4b8e-9d55-0d1f6f0a9c11')).toBe('workflows')
	})

	it('picks the more specific automation destination first', () => {
		expect(navDestination('/automations/connections')).toBe('connections')
		expect(navDestination('/automations/connections/abc')).toBe('connections')
		expect(navDestination('/automations/quarantine')).toBe('quarantine')
	})

	it('matches whole path segments', () => {
		expect(navDestination('/settings/storage')).toBe('settings')
		expect(navDestination('/shares')).toBe('shares')
		expect(navDestination('/sharesx')).toBeNull()
		expect(navDestination('/upload-requests')).toBe('uploadRequests')
		expect(navDestination('/trash')).toBe('trash')
		expect(navDestination('/duplicates')).toBe('duplicates')
	})
})

describe('navSections', () => {
	it('lists every sidebar destination once, each resolving to itself', () => {
		const pages = navSections.flatMap(s => s.pages)
		expect(new Set(pages.map(p => p.destination)).size).toBe(pages.length)
		for (const page of pages) expect(navDestination(page.to)).toBe(page.destination)
	})
})
