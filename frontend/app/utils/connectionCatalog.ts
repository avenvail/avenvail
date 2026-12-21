export const connectionCategoryOrder = ['ai', 'ocr', 'transcription', 'media', 'notifications', 'email', 'storage', 'libraries', 'smart-home', 'webhooks', 'other']
export const connectionGroupOrder = ['hosted', 'local', 'gateways', 'custom']
export const customConnectionGroup = 'custom'

export interface CatalogService {
	key: string
	name: string
	description: string
	keywords: string[]
	category: string
	group: string | null
}

export interface CatalogSubsection<T> {
	id: string
	group: string | null
	items: T[]
}

export interface CatalogSection<T> {
	id: string
	category: string | null
	subsections: CatalogSubsection<T>[]
}

export interface CatalogOptions {
	category: string | null
	query: string
	categoryName: (id: string) => string
	groupName?: (category: string, group: string) => string
}

const collator = new Intl.Collator('en', { sensitivity: 'base', numeric: true })
const whitespace = /\s+/
const nameSeparators = /[\s\-.()]+/

function categoryRank(id: string) {
	const i = connectionCategoryOrder.indexOf(id)
	return i < 0 ? connectionCategoryOrder.length - 1 : i
}

function groupRank(id: string | null) {
	if (id === customConnectionGroup) return connectionGroupOrder.length + 1
	if (id === null) return -1
	const i = connectionGroupOrder.indexOf(id)
	return i < 0 ? connectionGroupOrder.length : i
}

export function isCustomService(service: Pick<CatalogService, 'group'>) {
	return service.group === customConnectionGroup
}

export function byName(a: CatalogService, b: CatalogService) {
	return collator.compare(a.name, b.name) || a.key.localeCompare(b.key)
}

function customLast(a: CatalogService, b: CatalogService) {
	return Number(isCustomService(a)) - Number(isCustomService(b))
}

export function sortCategories(ids: Iterable<string>) {
	return [...new Set(ids)].sort((a, b) => categoryRank(a) - categoryRank(b) || a.localeCompare(b))
}

export function searchWords(query: string) {
	return query.trim().toLowerCase().split(whitespace).filter(Boolean)
}

/** The category and subheading names a service is listed under, which search also matches. */
export function serviceLabels(service: CatalogService, categoryName: (id: string) => string, groupName?: (category: string, group: string) => string) {
	return [categoryName(service.category), ...(service.group && groupName ? [groupName(service.category, service.group)] : [])]
}

/** How well a service matches every search word: 0 when one of them doesn't match. */
export function serviceRelevance(service: CatalogService, words: string[], labels: string | string[] = '') {
	if (!words.length) return 0
	const name = service.name.toLowerCase()
	const nameWords = name.split(nameSeparators).filter(Boolean)
	const keywords = service.keywords.map(k => k.toLowerCase())
	const description = service.description.toLowerCase()
	const listedUnder = (Array.isArray(labels) ? labels : [labels]).join(' ').toLowerCase()
	let score = name === words.join(' ') ? 100 : 0
	for (const word of words) {
		const best = name.startsWith(word)
			? 40
			: nameWords.some(w => w.startsWith(word))
				? 30
				: name.includes(word)
					? 20
					: keywords.some(k => k === word || k.startsWith(word))
						? 15
						: keywords.some(k => k.includes(word))
							? 10
							: description.includes(word)
								? 5
								: listedUnder.includes(word) ? 2 : 0
		if (!best) return 0
		score += best
	}
	return score
}

/** Services as the add-connection picker lists them: browsing by category and subheading, or search results by relevance. */
export function connectionCatalog<T extends CatalogService>(services: T[], options: CatalogOptions): CatalogSection<T>[] {
	const words = searchWords(options.query)
	const inCategory = options.category ? services.filter(s => s.category === options.category) : services

	if (words.length) {
		const scored = inCategory
			.map(service => ({ service, score: serviceRelevance(service, words, serviceLabels(service, options.categoryName, options.groupName)) }))
			.filter(x => x.score > 0)
			.sort((a, b) => customLast(a.service, b.service) || b.score - a.score || byName(a.service, b.service))
		return scored.length ? [{ id: 'results', category: options.category, subsections: [{ id: 'results', group: null, items: scored.map(x => x.service) }] }] : []
	}

	if (options.category) {
		const groups = [...new Set(inCategory.map(s => s.group))].sort((a, b) => groupRank(a) - groupRank(b) || (a ?? '').localeCompare(b ?? ''))
		const subsections = groups.map(group => ({
			id: `${options.category}-${group ?? 'none'}`,
			group,
			items: inCategory.filter(s => s.group === group).sort(byName),
		}))
		return subsections.length ? [{ id: options.category, category: options.category, subsections }] : []
	}

	return sortCategories(services.map(s => s.category)).map((category) => {
		const items = services.filter(s => s.category === category)
		const listed = items.filter(s => !isCustomService(s)).sort(byName)
		const custom = items.filter(isCustomService).sort(byName)
		const subsections: CatalogSubsection<T>[] = listed.length
			? [{ id: `${category}-listed`, group: null, items: listed }, ...(custom.length ? [{ id: `${category}-custom`, group: customConnectionGroup, items: custom }] : [])]
			: [{ id: `${category}-custom`, group: null, items: custom }]
		return { id: category, category, subsections }
	})
}

/** Services in each category, counting only search matches while searching. */
export function connectionCategoryCounts(services: CatalogService[], query: string, categoryName: (id: string) => string, groupName?: (category: string, group: string) => string) {
	const words = searchWords(query)
	const counts = new Map<string | null, number>()
	for (const service of services) {
		if (words.length && !serviceRelevance(service, words, serviceLabels(service, categoryName, groupName))) continue
		counts.set(service.category, (counts.get(service.category) ?? 0) + 1)
		counts.set(null, (counts.get(null) ?? 0) + 1)
	}
	return counts
}
