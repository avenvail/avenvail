import type * as Api from '~/api/generated'

export type DuplicateSort = 'wasted' | 'count' | 'name'
export const duplicateSorts: DuplicateSort[] = ['wasted', 'count', 'name']

export function hasMetadata(copy: Api.DuplicateCopy) {
	return copy.tags.length > 0 || copy.fields > 0 || copy.attachments > 0
}

/** How many of the copies about to be trashed have links that would stop working, or tags, fields or attachments. */
export function trashWarnings(copies: Api.DuplicateCopy[]) {
	return {
		shared: copies.filter(c => c.shares > 0).length,
		metadata: copies.filter(hasMetadata).length,
	}
}

export interface DuplicateTotals {
	groups: number
	extra: number
	wasted: number
}
