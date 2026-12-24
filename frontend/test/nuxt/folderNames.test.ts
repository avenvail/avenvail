import { describe, expect, it } from 'vitest'
import { sameFolderName } from '~/utils/folderNames'

describe('sameFolderName', () => {
	it('ignores case and how accents are written', () => {
		expect(sameFolderName('Bills', 'bILLS')).toBe(true)
		expect(sameFolderName('Caf\u00E9', 'CAFE\u0301')).toBe(true)
		expect(sameFolderName('\u03C3', '\u03C2')).toBe(true)
	})

	it('keeps names apart that the server keeps apart', () => {
		expect(sameFolderName('Straße', 'Strasse')).toBe(false)
		expect(sameFolderName('ılık', 'ILIK')).toBe(false)
		expect(sameFolderName('Cafe', 'Café')).toBe(false)
	})
})
