import type * as Api from '~/api/generated'

/** The most ids a bulk request takes. */
export const bulkBatchSize = 500

export function batches<T>(items: readonly T[], size: number): T[][] {
	return Array.from({ length: Math.ceil(items.length / size) }, (_, i) => items.slice(i * size, (i + 1) * size))
}

/** A bulk result over any number of ids. When a later batch fails, `error` says why and `unsent` counts the ids from that batch on. */
export type BatchedBulkResult = Api.BulkResult & { error?: unknown, unsent: number }

/**
 * Runs a bulk action in batches the server accepts, one after another, and adds up the results. Throws only when the
 * first batch fails, so whatever was already changed is always reported.
 */
export async function sendInBatches(ids: string[], send: (ids: string[]) => Promise<{ data: Api.BulkResult }>, onProgress?: (done: number) => void): Promise<BatchedBulkResult> {
	const [first, ...rest] = batches(ids, bulkBatchSize)
	if (!first) return { items: [], succeeded: 0, failed: 0, trashed: null, tag: null, unsent: 0 }
	const { data } = await send(first)
	const total: BatchedBulkResult = { ...data, items: [...data.items], unsent: 0 }
	let sent = first.length
	for (const batch of rest) {
		onProgress?.(sent)
		try {
			const { data } = await send(batch)
			total.items.push(...data.items)
			total.succeeded += data.succeeded
			total.failed += data.failed
			sent += batch.length
		}
		catch (error) {
			return { ...total, error, unsent: ids.length - sent }
		}
	}
	return total
}
