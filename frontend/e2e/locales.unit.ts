import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { baseCompile, createParser } from '@intlify/message-compiler'
import { expect, test } from '@playwright/test'
import { formatLocaleFor, languageName, languageTag, localeFiles, pluralCategories, pluralRule, textDirection, uiLocaleName } from '../i18n/locales'

const dir = fileURLToPath(new URL('../i18n/locales', import.meta.url))
const read = (file: string) => JSON.parse(readFileSync(`${dir}/${file}`, 'utf8')) as Record<string, unknown>

function strings(value: unknown, path = ''): [string, unknown][] {
	if (value && typeof value === 'object') return Object.entries(value).flatMap(([k, v]) => strings(v, path ? `${path}.${k}` : k))
	return [[path, value]]
}

interface Node {
	type: number
	key?: string | number
	value?: string
	items?: Node[]
	cases?: Node[]
}

const parser = createParser({ onError: () => {} })
const forms = (message: string) => {
	const body = parser.parse(message).body as Node
	return body.cases ?? [body]
}
const placeholders = (message: string) => {
	const keys = new Set<string>()
	const visit = (node: Node) => {
		if (node.type === 4 || node.type === 5) keys.add(String(node.key))
		node.items?.forEach(visit)
		node.cases?.forEach(visit)
	}
	forms(message).forEach(visit)
	return [...keys].sort()
}
const isEmpty = (form: Node) => (form.items ?? []).every(item => (item.type === 3 || item.type === 9) && !item.value?.trim())

function syntaxErrors(message: string) {
	const errors: string[] = []
	baseCompile(message, { onError: e => errors.push(e.message) })
	return errors
}

test('languages are the files, English first, with canonical codes', () => {
	expect(localeFiles(['fr.json', 'en.json', 'pt_BR.json', 'zh-hans.json', 'README.md'])).toEqual([
		{ code: 'en', file: 'en.json' },
		{ code: 'fr', file: 'fr.json' },
		{ code: 'pt-BR', file: 'pt_BR.json' },
		{ code: 'zh-Hans', file: 'zh-hans.json' },
	])
	expect(languageTag('en')).toBe('en-US')
	expect(() => new Intl.DateTimeFormat(localeFiles(['pt_BR.json'])[0]!.code)).not.toThrow()
})

test('each language is named in itself', () => {
	expect(languageName('en')).toBe('English')
	expect(languageName('de')).toBe('Deutsch')
	expect(languageName('fr')).toBe('Français')
	expect(languageName('pt-BR')).toBe('Português (Brasil)')
})

test('the page direction follows the language', () => {
	expect(textDirection('ar')).toBe('rtl')
	expect(textDirection('he')).toBe('rtl')
	expect(textDirection('fil')).toBe('ltr')
	expect(textDirection('pt-BR')).toBe('ltr')
})

test('the Nuxt UI locale is the exact match, then one in the same script', () => {
	const available = ['en', 'de', 'de_ch', 'fa_ir', 'nb_no', 'pt', 'pt_br', 'sr', 'sr_latn', 'zh_cn', 'zh_tw']
	expect(uiLocaleName('de-CH', available)).toBe('de_ch')
	expect(uiLocaleName('pt-BR', available)).toBe('pt_br')
	expect(uiLocaleName('de-AT', available)).toBe('de')
	expect(uiLocaleName('fa', available)).toBe('fa_ir')
	expect(uiLocaleName('nb', available)).toBe('nb_no')
	expect(uiLocaleName('zh-Hans', available)).toBe('zh_cn')
	expect(uiLocaleName('zh-Hant', available)).toBe('zh_tw')
	expect(uiLocaleName('zh-HK', available)).toBe('zh_tw')
	expect(uiLocaleName('sr-Latn-RS', available)).toBe('sr_latn')
	expect(uiLocaleName('sr', available)).toBe('sr')
	expect(uiLocaleName('fil', available)).toBeUndefined()
})

test('dates use the selected script or region, or the browser\'s variant of a bare language', () => {
	expect(formatLocaleFor('sr-Latn', ['sr-Cyrl', 'en'])).toBe('sr-Latn')
	expect(formatLocaleFor('pt-BR', ['pt-PT'])).toBe('pt-BR')
	expect(formatLocaleFor('en', ['de', 'en-GB'])).toBe('en-GB')
	expect(formatLocaleFor('en', ['de'])).toBe('en')
})

test('plural forms are the CLDR categories for whole numbers, with an optional leading form for zero', () => {
	expect(pluralCategories('pl')).toEqual(['one', 'few', 'many'])
	expect(pluralCategories('fr')).toEqual(['one', 'many', 'other'])
	expect(pluralCategories('br')).toEqual(['one', 'two', 'few', 'many', 'other'])
	expect(pluralCategories('ja')).toEqual(['other'])
	const pl = pluralRule('pl')
	expect([1, 3, 5, 22, 25].map(n => pl(n, 3))).toEqual([0, 1, 2, 1, 2])
	expect([0, 1, 3, 5].map(n => pl(n, 4))).toEqual([0, 1, 2, 3])
	const fr = pluralRule('fr')
	expect([0, 1, 2, 1e6].map(n => fr(n, 3))).toEqual([0, 0, 2, 1])
	const br = pluralRule('br')
	expect([1, 2, 3, 1e6, 5].map(n => br(n, 5))).toEqual([0, 1, 2, 3, 4])
	expect([0, 1, 1e6].map(n => br(n, 6))).toEqual([0, 1, 4])
	const ja = pluralRule('ja')
	expect([0, 1, 5].map(n => ja(n, 1))).toEqual([0, 0, 0])
	expect([0, 1, 5].map(n => ja(n, 2))).toEqual([0, 1, 1])
})

test('plural forms come from the parsed message', () => {
	expect(forms('{\'/\'} | {n} Datei | {n} Dateien').map(isEmpty)).toEqual([false, false, false])
	expect(forms('Keine Dateien |  | {n} Dateien').map(isEmpty)).toEqual([false, true, false])
	expect(forms('{\'\'} | {n} Datei | {n} Dateien').map(isEmpty)).toEqual([true, false, false])
	expect(forms('{\' \'}').map(isEmpty)).toEqual([true])
	expect(forms('{\'\'}').map(isEmpty)).toEqual([true])
	expect(forms('{\'/\'}').map(isEmpty)).toEqual([false])
	expect(forms('Ein {\'|\'} Zeichen')).toHaveLength(1)
	expect(placeholders('{n} {\'{name}\'} von {name} | {count}')).toEqual(['count', 'n', 'name'])
})

test('the check rejects broken translations', () => {
	expect(syntaxErrors(' | {n} Datei | {n} Dateien')).not.toEqual([])
	expect(syntaxErrors('Antwort an {name')).not.toEqual([])
	expect(syntaxErrors('Keine Dateien | {n} Datei | {n} Dateien')).toEqual([])
	expect(syntaxErrors('E-Mail an hilfe{\'@\'}example.com')).toEqual([])
})

const english = new Map(strings(read('en.json')))
const englishForms = pluralCategories('en').length

test('English strings pass the checks translators see in Weblate', () => {
	const problems = [...english].flatMap(([key, message]) => {
		if (typeof message !== 'string') return []
		if (message.includes('...')) return [`${key}: use … instead of three dots`]
		if (/\w\((s|es)\)/.test(message)) return [`${key}: write a plural (one | other) instead of (s)`]
		return []
	})
	expect(problems).toEqual([])
})

for (const { code, file } of localeFiles(readdirSync(dir)).filter(l => l.code !== 'en')) {
	test(`${file} fits the English strings`, () => {
		const problems: string[] = []
		const categories = pluralCategories(code)
		for (const [key, message] of strings(read(file))) {
			const source = english.get(key)
			if (typeof source !== 'string') {
				problems.push(`${key}: not in en.json`)
				continue
			}
			if (typeof message !== 'string' || !message.trim()) {
				problems.push(`${key}: empty; leave it out to show the English text`)
				continue
			}
			for (const error of syntaxErrors(message)) problems.push(`${key}: ${error}`)
			if (placeholders(message).join() !== placeholders(source).join()) problems.push(`${key}: placeholders ${placeholders(message).join(', ') || 'none'}, English has ${placeholders(source).join(', ') || 'none'}`)
			if (forms(source).length > 1) {
				const needed = forms(source).length > englishForms ? ['none', ...categories] : categories
				if (forms(message).length !== needed.length) problems.push(`${key}: ${forms(message).length} plural forms; ${code} needs ${needed.length}: ${needed.join(', ')}`)
				else if (forms(message).some(isEmpty)) problems.push(`${key}: a plural form is empty`)
			}
			else if (forms(message).length > 1) problems.push(`${key}: has |, which separates plural forms; write {'|'} for the character`)
			else if (isEmpty(forms(message)[0]!)) problems.push(`${key}: empty; leave it out to show the English text`)
		}
		expect(problems).toEqual([])
	})
}
