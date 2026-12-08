const categoryOrder: Intl.LDMLPluralRule[] = ['zero', 'one', 'two', 'few', 'many', 'other']
// Whole numbers that reach every integer plural category in CLDR, including the ones for millions.
const wholeNumbers = [...Array.from({ length: 1001 }, (_, n) => n), ...[4, 5, 6, 7, 8, 9].map(k => 10 ** k), 2e6, 3e6, 5e6, 1e7]
const rtlScripts = ['Adlm', 'Arab', 'Hebr', 'Mand', 'Nkoo', 'Rohg', 'Samr', 'Syrc', 'Thaa']

export interface LocaleFile {
	code: string
	file: string
}

export function localeFiles(files: string[]): LocaleFile[] {
	return files
		.filter(f => f.endsWith('.json'))
		.map((file) => {
			const name = file.slice(0, -'.json'.length)
			return { code: name === 'en' ? 'en' : Intl.getCanonicalLocales(name.replaceAll('_', '-'))[0]!, file }
		})
		.sort((a, b) => a.code === 'en' ? -1 : b.code === 'en' ? 1 : a.code.localeCompare(b.code))
}

export function languageTag(code: string) {
	return code === 'en' ? 'en-US' : code
}

export function languageName(code: string) {
	const name = new Intl.DisplayNames([code], { type: 'language' }).of(code) ?? code
	return name.charAt(0).toLocaleUpperCase(code) + name.slice(1)
}

export function textDirection(code: string): 'ltr' | 'rtl' {
	return rtlScripts.includes(new Intl.Locale(code).maximize().script ?? '') ? 'rtl' : 'ltr'
}

export function uiLocaleName(code: string, available: string[]) {
	const exact = code.toLowerCase().replaceAll('-', '_')
	if (available.includes(exact)) return exact
	const wanted = new Intl.Locale(code).maximize()
	const sameScript = available
		.map(name => ({ name, locale: new Intl.Locale(name.replaceAll('_', '-')).maximize() }))
		.filter(c => c.locale.language === wanted.language && c.locale.script === wanted.script)
	return (sameScript.find(c => c.locale.region === wanted.region)
		?? sameScript.find(c => c.name === wanted.language)
		?? sameScript[0])?.name
}

/** The selected language when it names a script or region; otherwise the browser's regional variant of it (en-GB dates for en). */
export function formatLocaleFor(selected: string, preferred: readonly string[]) {
	const locale = new Intl.Locale(selected)
	if (locale.script || locale.region) return selected
	return preferred.find(l => new Intl.Locale(l).language === locale.language) ?? selected
}

function englishRule(choice: number, choicesLength: number) {
	choice = Math.abs(choice)
	if (choicesLength === 2) return choice === 1 ? 0 : 1
	return choice ? Math.min(choice, 2) : 0
}

export function pluralCategories(code: string) {
	const rules = new Intl.PluralRules(code)
	const used = new Set(wholeNumbers.map(n => rules.select(n)))
	return categoryOrder.filter(c => used.has(c))
}

export function pluralRule(code: string) {
	const rules = new Intl.PluralRules(code)
	const categories = pluralCategories(code)
	return (choice: number, choicesLength: number) => {
		const found = categories.indexOf(rules.select(Math.abs(choice)))
		const index = found >= 0 ? found : categories.length - 1
		if (choicesLength === categories.length) return index
		if (choicesLength === categories.length + 1) return choice === 0 ? 0 : index + 1
		return englishRule(choice, choicesLength)
	}
}
