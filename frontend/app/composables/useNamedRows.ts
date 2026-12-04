interface NamedRowsOptions<T> {
	model: Ref<unknown>
	/** Keeps which rows still have a generated key, across remounts of the step's editor. */
	stateKey: string
	keyOf: (row: T) => string
	/** A unique key for a name, ignoring the row at `except`. */
	makeKey: (name: string, except?: number) => string
	/** The name shown for a row; empty when it has none. */
	name: (row: T) => string
	requiredMessage: () => string
	duplicateMessage: () => string
	issues: () => ValidationIssue[]
	/** The setting's JSON pointer, to match server issues to rows. */
	path: () => string
	root: Ref<HTMLElement | null>
	/** The attribute on each row's name input that holds its index. */
	inputAttribute: string
}

/**
 * A list of named rows edited in a table: new rows get a provisional key that follows their name until it is first
 * settled, names must be present and unique, and focus can move to a row's name once it renders.
 */
export function useNamedRows<T>(o: NamedRowsOptions<T>) {
	const rows: ComputedRef<T[]> = computed(() => (Array.isArray(o.model.value) ? o.model.value : []) as T[])
	const provisional = useState<Set<string>>(o.stateKey, () => new Set())
	const touched = ref(new Set<number>())
	const pendingFocus = ref<number | null>(null)

	function commit(next: T[]) {
		o.model.value = next.length ? next : undefined
	}

	function focusRow(index: number) {
		pendingFocus.value = index
	}

	watch([rows, pendingFocus], () => {
		const index = pendingFocus.value
		if (index === null) return
		const input = o.root.value?.querySelector<HTMLInputElement>(`input[${o.inputAttribute}="${index}"]`)
		if (!input) return
		pendingFocus.value = null
		input.focus()
	}, { flush: 'post' })

	/** Adds a key that should follow the row's name until it is settled. */
	function markProvisional(key: string) {
		provisional.value = new Set(provisional.value).add(key)
	}

	/** The row's key after a rename: a provisional key follows the new name. */
	function rekey(index: number, name: string) {
		const key = o.keyOf(rows.value[index]!)
		if (!provisional.value.has(key)) return key
		const next = o.makeKey(name, index)
		const marked = new Set(provisional.value)
		marked.delete(key)
		marked.add(next)
		provisional.value = marked
		return next
	}

	/** Called when a row's name loses focus: shows a missing name and keeps a named row's key from now on. */
	function settle(index: number) {
		touched.value = new Set(touched.value).add(index)
		const row = rows.value[index]
		if (!row || !o.name(row) || !provisional.value.has(o.keyOf(row))) return
		const next = new Set(provisional.value)
		next.delete(o.keyOf(row))
		provisional.value = next
	}

	/** Rows moved or left, so indexes no longer match what was touched. */
	function resetTouched() {
		touched.value = new Set()
	}

	const names = computed(() => rows.value.map(r => o.name(r).toLocaleLowerCase()))

	function rowError(index: number) {
		const name = names.value[index]
		if (!name && touched.value.has(index)) return o.requiredMessage()
		if (name && names.value.indexOf(name) !== index) return o.duplicateMessage()
		return o.issues().find(i => i.severity === 'error' && i.path?.startsWith(`${o.path()}/${index}`))?.message
	}

	return { rows, provisional, commit, focusRow, markProvisional, rekey, settle, resetTouched, rowError }
}
