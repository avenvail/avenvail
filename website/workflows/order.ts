import type { WorkflowPage } from './library.ts'

const aiOrder = ['none', 'optional', 'required']

/** Pages that need no AI first, then by title. */
export function sortPages<T extends Pick<WorkflowPage, 'ai' | 'title'>>(pages: T[]) {
	return [...pages].sort((a, b) => aiOrder.indexOf(a.ai) - aiOrder.indexOf(b.ai) || a.title.localeCompare(b.title))
}

/** The featured pages, in their order. */
export function featuredPages<T extends Pick<WorkflowPage, 'featured'>>(pages: T[]) {
	return pages.filter(p => p.featured > 0).sort((a, b) => a.featured - b.featured)
}
