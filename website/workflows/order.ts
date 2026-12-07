import type { WorkflowPage } from './library.ts'

const aiOrder = ['none', 'optional', 'required']

/** Pages that need no AI first, then by title. */
export function sortPages<T extends Pick<WorkflowPage, 'ai' | 'title'>>(pages: T[]) {
	return [...pages].sort((a, b) => aiOrder.indexOf(a.ai) - aiOrder.indexOf(b.ai) || a.title.localeCompare(b.title))
}

/** Two pages claiming the same Featured position, or null. */
export function featuredProblem<T extends Pick<WorkflowPage, 'featured' | 'slug'>>(pages: T[]) {
	const taken = new Map<number, string>()
	for (const p of pages.filter(p => p.featured > 0)) {
		const other = taken.get(p.featured)
		if (other) return `${other} and ${p.slug} are both featured: ${p.featured}.`
		taken.set(p.featured, p.slug)
	}
	return null
}

/** The featured pages, in their order. */
export function featuredPages<T extends Pick<WorkflowPage, 'featured'>>(pages: T[]) {
	return pages.filter(p => p.featured > 0).sort((a, b) => a.featured - b.featured)
}
