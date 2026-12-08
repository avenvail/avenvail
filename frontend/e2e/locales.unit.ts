import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { expect, test } from '@playwright/test'
import { languageName, languageTag, localeCodes, pluralCategories, pluralRule, uiLocaleName } from '../i18n/locales'

const dir = fileURLToPath(new URL('../i18n/locales', import.meta.url))
const read = (code: string) => JSON.parse(readFileSync(`${dir}/${code}.json`, 'utf8')) as Record<string, unknown>

function strings(value: unknown, path = ''): [string, string][] {
	if (typeof value === 'string') return [[path, value]]
	if (value && typeof value === 'object') return Object.entries(value).flatMap(([k, v]) => strings(v, path ? `${path}.${k}` : k))
	return [[path, String(value)]]
}

const withoutLiterals = (message: string) => message.replace(/\{'[^']*'\}/g, '')
const placeholders = (message: string) => [...new Set([...withoutLiterals(message).matchAll(/\{\s*(\w+)\s*\}/g)].map(m => m[1]))].sort()
const forms = (message: string) => withoutLiterals(message).split('|').length

test('languages are the files, English first', () => {
	expect(localeCodes(['fr.json', 'en.json', 'de.json', 'README.md'])).toEqual(['en', 'de', 'fr'])
	expect(languageTag('pt_BR')).toBe('pt-BR')
	expect(languageTag('en')).toBe('en-US')
})

test('each language is named in itself', () => {
	expect(languageName('de')).toBe('Deutsch')
	expect(languageName('fr')).toBe('Français')
	expect(languageName('pt-BR')).toBe('Português (Brasil)')
})

test('the Nuxt UI locale is the exact match, then the base language', () => {
	const available = ['en', 'de', 'de_ch', 'pt', 'pt_br']
	expect(uiLocaleName('de-CH', available)).toBe('de_ch')
	expect(uiLocaleName('pt_BR', available)).toBe('pt_br')
	expect(uiLocaleName('de-AT', available)).toBe('de')
	expect(uiLocaleName('xx', available)).toBeUndefined()
})

test('plural forms follow the language, with an optional leading form for zero', () => {
	expect(pluralCategories('pl')).toEqual(['one', 'few', 'many'])
	expect(pluralCategories('fr')).toEqual(['one', 'other'])
	const pl = pluralRule('pl')
	expect([1, 3, 5, 22, 25].map(n => pl(n, 3))).toEqual([0, 1, 2, 1, 2])
	expect([0, 1, 3, 5].map(n => pl(n, 4))).toEqual([0, 1, 2, 3])
	const fr = pluralRule('fr')
	expect([0, 1, 2].map(n => fr(n, 2))).toEqual([0, 0, 1])
	expect([0, 1, 2].map(n => fr(n, 3))).toEqual([0, 1, 2])
	const ja = pluralRule('ja')
	expect([0, 1, 5].map(n => ja(n, 1))).toEqual([0, 0, 0])
	expect([0, 1, 5].map(n => ja(n, 2))).toEqual([0, 1, 1])
})

const english = new Map(strings(read('en')))

for (const code of localeCodes(readdirSync(dir)).filter(c => c !== 'en')) {
	test(`${code}.json fits the English strings`, () => {
		const problems: string[] = []
		const allowed = [pluralCategories(code).length, pluralCategories(code).length + 1]
		for (const [key, message] of strings(read(code))) {
			const source = english.get(key)
			if (source === undefined) {
				problems.push(`${key}: not in en.json`)
				continue
			}
			if (placeholders(message).join() !== placeholders(source).join()) problems.push(`${key}: placeholders ${placeholders(message).join(', ') || 'none'}, English has ${placeholders(source).join(', ') || 'none'}`)
			if (forms(source) > 1 && !allowed.includes(forms(message))) problems.push(`${key}: ${forms(message)} plural forms; ${code} needs ${allowed.join(' or ')}`)
			if (forms(source) === 1 && forms(message) > 1) problems.push(`${key}: has |, which separates plural forms; write {'|'} for the character`)
		}
		expect(problems).toEqual([])
	})
}
