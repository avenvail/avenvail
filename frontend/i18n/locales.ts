const categoryOrder: Intl.LDMLPluralRule[] = ['zero', 'one', 'two', 'few', 'many', 'other']

export function localeCodes(files: string[]) {
	return files
		.filter(f => f.endsWith('.json'))
		.map(f => f.slice(0, -'.json'.length))
		.sort((a, b) => a === 'en' ? -1 : b === 'en' ? 1 : a.localeCompare(b))
}

export function languageTag(code: string) {
	return code === 'en' ? 'en-US' : code.replace('_', '-')
}

export function languageName(code: string) {
	const tag = code.replace('_', '-')
	const name = new Intl.DisplayNames([tag], { type: 'language' }).of(tag) ?? code
	return name.charAt(0).toLocaleUpperCase(tag) + name.slice(1)
}

export function uiLocaleName(code: string, available: string[]) {
	const tag = languageTag(code).toLowerCase()
	const exact = tag.replace('-', '_')
	if (available.includes(exact)) return exact
	const base = tag.split('-')[0]!
	return available.includes(base) ? base : undefined
}

function englishRule(choice: number, choicesLength: number) {
	choice = Math.abs(choice)
	if (choicesLength === 2) return choice === 1 ? 0 : 1
	return choice ? Math.min(choice, 2) : 0
}

export function pluralCategories(code: string) {
	const rules = new Intl.PluralRules(languageTag(code))
	const counts = Array.from({ length: 101 }, (_, n) => rules.select(n))
	return categoryOrder.filter(c => counts.includes(c))
}

export function pluralRule(code: string) {
	const rules = new Intl.PluralRules(languageTag(code))
	const categories = pluralCategories(code)
	return (choice: number, choicesLength: number) => {
		const found = categories.indexOf(rules.select(Math.abs(choice)))
		const index = found >= 0 ? found : categories.length - 1
		if (choicesLength === categories.length) return index
		if (choicesLength === categories.length + 1) return choice === 0 ? 0 : index + 1
		return englishRule(choice, choicesLength)
	}
}
