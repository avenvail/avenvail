const combining = /[̀-ͯ]/g
const spaces = /\s+/g
const separators = /[^\p{L}\p{N}]+/u

/** Lowercase, without accents and repeated spaces, for matching typed text against names. */
export function normalizeText(text: string) {
	return text.toLocaleLowerCase().normalize('NFKD').replace(combining, '').replace(spaces, ' ').trim()
}

export function textWords(text: string) {
	return normalizeText(text).split(separators).filter(Boolean)
}

function nameScore(name: string, query: string, tokens: string[]) {
	const value = normalizeText(name)
	if (!value) return 0
	if (value === query) return 5
	if (value.startsWith(query)) return 4
	const words = textWords(value)
	if (words.some(w => w.startsWith(query))) return 3
	if (value.includes(query)) return 2
	if (tokens.length > 1 && tokens.every(token => words.some(w => w.startsWith(token)))) return 1
	return 0
}

/**
 * The items whose name matches the query, best first: exact, prefix, word start, anywhere, then every word of the query
 * starting a word of the name. Other names, such as a type, only count below every match on the main name.
 */
export function matchByName<T>(items: readonly T[], rawQuery: string, name: (item: T) => string, limit: number, others?: (item: T) => (string | null | undefined)[]) {
	const query = normalizeText(rawQuery)
	if (!query) return []
	const tokens = textWords(query)
	const scored: { item: T, score: number, name: string }[] = []
	for (const item of items) {
		let score = nameScore(name(item), query, tokens) * 10
		if (!score && others) score = Math.max(0, ...others(item).map(o => o ? nameScore(o, query, tokens) : 0))
		if (score) scored.push({ item, score, name: name(item) })
	}
	return scored
		.sort((a, b) => b.score - a.score || a.name.localeCompare(b.name))
		.slice(0, limit)
		.map(s => s.item)
}
