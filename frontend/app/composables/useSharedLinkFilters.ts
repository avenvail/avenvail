import type * as Api from '~/api/generated'

export const shareStates = ['active', 'inactive', 'all'] as const
export const shareAccesses = ['public', 'password'] as const
export const shareExpiries = ['never', 'soon'] as const
export const shareSorts = ['created', 'expires', 'activity'] as const

type ShareListQuery = NonNullable<Api.ListSharesData['query']>
type QueryPatch = Record<string, string | undefined>

function pick<T extends string>(values: readonly T[], value: unknown): T | undefined {
	return values.includes(value as T) ? value as T : undefined
}

/** The shared links page's tab, search, filters and sort, kept in the route query. */
export function useSharedLinkFilters() {
	const route = useRoute()
	const router = useRouter()

	let pending: QueryPatch | null = null
	let writing: Promise<void> | null = null

	/** Several changes in one tick are merged, so none overwrites another. */
	function patch(next: QueryPatch) {
		pending = { ...pending, ...next }
		writing ??= (async () => {
			try {
				while (pending) {
					const query: QueryPatch = { ...route.query as QueryPatch, ...pending }
					pending = null
					for (const key of Object.keys(query)) {
						if (query[key] === undefined || query[key] === '') delete query[key]
					}
					await router.replace({ query })
				}
			}
			finally {
				writing = null
			}
		})()
		return writing
	}

	const state = computed({
		get: () => pick(shareStates, route.query.state) ?? 'active',
		set: v => patch({ state: v === 'active' ? undefined : v }),
	})
	const access = computed({
		get: () => pick(shareAccesses, route.query.access),
		set: v => patch({ access: v }),
	})
	const expiry = computed({
		get: () => pick(shareExpiries, route.query.expiry),
		set: v => patch({ expiry: v }),
	})
	const sort = computed({
		get: () => pick(shareSorts, route.query.sort) ?? 'created',
		set: v => patch({ sort: v === 'created' ? undefined : v }),
	})
	const file = computed({
		get: () => typeof route.query.file === 'string' && route.query.file ? route.query.file : undefined,
		set: v => patch({ file: v }),
	})
	const q = computed(() => typeof route.query.q === 'string' ? route.query.q.trim() : '')

	const search = ref(q.value)
	let searchTimer: ReturnType<typeof setTimeout> | undefined
	watch(search, (v) => {
		clearTimeout(searchTimer)
		searchTimer = setTimeout(() => {
			if (v.trim() !== q.value) patch({ q: v.trim() || undefined })
		}, 250)
	})
	watch(q, (v) => {
		if (v !== search.value.trim()) search.value = v
	})
	onScopeDispose(() => clearTimeout(searchTimer))

	const filtered = computed(() => !!(q.value || access.value || expiry.value || file.value))

	function clearFilters() {
		clearTimeout(searchTimer)
		search.value = ''
		return patch({ q: undefined, access: undefined, expiry: undefined, file: undefined })
	}

	const query = computed<ShareListQuery>(() => ({
		state: state.value,
		q: q.value || undefined,
		access: access.value,
		expiry: expiry.value,
		file: file.value,
		sort: sort.value,
	}))

	return { state, access, expiry, file, sort, search, q, filtered, clearFilters, query }
}
