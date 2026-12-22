import type * as Api from '~/api/generated'

export type BulkItem = Api.BulkItem
export type BulkResult = Api.BulkResult

type Toast = ReturnType<typeof useToast>
type Translate = ReturnType<typeof useI18n>['t']

/** A success toast for a bulk result, or a warning that says how many items failed or why it stopped partway. */
export function bulkToast(toast: Toast, t: Translate, result: BatchedBulkResult, title: string, description: string, actions?: { label: string, onClick: () => void }[]) {
	if (result.failed || result.error) {
		const problem = result.error
			? t('bulk.stopped', { ok: result.succeeded, left: result.failed + result.unsent, reason: problemMessage(result.error) })
			: t('bulk.partial', { ok: result.succeeded, failed: result.failed }, result.failed)
		toast.add({ title, description: problem, color: 'warning', icon: 'i-lucide-triangle-alert', actions: actions?.map(a => ({ ...a, color: 'neutral' as const, variant: 'outline' as const })) })
	}
	else {
		toast.add({ title, description, color: 'success', icon: 'i-lucide-check', actions: actions?.map(a => ({ ...a, color: 'neutral' as const, variant: 'outline' as const })) })
	}
}

export function useFileSelection(order: () => string[]) {
	const ids = ref(new Set<string>())
	const anchor = ref<string | null>(null)
	const size = computed(() => ids.value.size)

	function replace(next: Iterable<string>, newAnchor?: string | null) {
		ids.value = new Set(next)
		if (newAnchor !== undefined) anchor.value = newAnchor
		else if (anchor.value && !ids.value.has(anchor.value)) anchor.value = null
	}

	const has = (id: string) => ids.value.has(id)
	const only = (id: string) => replace([id], id)
	const clear = () => replace([], null)

	function toggle(id: string) {
		const next = new Set(ids.value)
		if (next.has(id)) next.delete(id)
		else next.add(id)
		replace(next, id)
	}

	function range(id: string, add = false) {
		const list = order()
		const from = anchor.value ? list.indexOf(anchor.value) : -1
		const to = list.indexOf(id)
		if (from < 0 || to < 0) return only(id)
		const span = list.slice(Math.min(from, to), Math.max(from, to) + 1)
		ids.value = new Set(add ? [...ids.value, ...span] : span)
	}

	function click(e: MouseEvent | KeyboardEvent, id: string) {
		if (e.shiftKey) range(id, e.ctrlKey || e.metaKey)
		else if (e.ctrlKey || e.metaKey) toggle(id)
		else only(id)
	}

	const selectAll = () => replace([...ids.value, ...order()], anchor.value)

	return { ids, anchor, size, has, only, clear, toggle, range, click, selectAll, replace }
}
