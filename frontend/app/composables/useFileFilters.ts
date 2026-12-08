import * as Api from '~/api/generated'

export type FileListQuery = NonNullable<Api.ListFilesData['query']>
type QueryPatch = Record<string, string | string[] | undefined>

const sortValues = ['newest', 'oldest', 'name-asc', 'name-desc', 'size-asc', 'size-desc']
const typeValues = ['image', 'video', 'audio', 'document', 'text', 'archive', 'other']

interface FileFiltersOptions {
	/** Tag names for turning old tag= links into search filters. */
	tags: { loaded: Ref<boolean>, byId: Ref<Map<string, { name: string }>> }
}

/** The files page's folder, search, filters and sort, kept in the route query. */
export function useFileFilters(o: FileFiltersOptions) {
	const route = useRoute()
	const router = useRouter()
	const { t, te } = useI18n()

	const folderId = computed(() => typeof route.query.folder === 'string' ? route.query.folder : null)
	const q = computed(() => typeof route.query.q === 'string' ? route.query.q.trim() : '')
	const subfoldersParam = computed(() => route.query.recursive === 'true' ? true : route.query.recursive === 'false' ? false : null)
	/** A folder lists only its own files; a search, or Include subfolders, reaches into its subfolders too. */
	const recursive = computed(() => subfoldersParam.value ?? !!q.value)
	const includeSubfolders = recursive
	const filtered = computed(() => !!q.value || subfoldersParam.value === true)
	const words = computed(() => hasSearchWords(q.value))

	const remembered = sortValues.find(v => v === readStored('avenvail.files.sort')) ?? 'newest'
	const sort = ref(words.value ? 'best' : remembered)
	let sortBeforeSearch = remembered
	watch(sort, (v) => {
		if (v !== 'best') writeStored('avenvail.files.sort', v)
	})
	watch(words, (now) => {
		if (now && sort.value !== 'best') {
			sortBeforeSearch = sort.value
			sort.value = 'best'
		}
		else if (!now && sort.value === 'best') {
			sort.value = sortBeforeSearch
		}
	})
	const sortOptions = computed(() => [...(words.value ? ['best'] : []), ...sortValues].map(value => ({ label: t(`files.sort.${value}`), value })))

	function setFilters(patch: QueryPatch, replace = false) {
		const query: QueryPatch = { ...route.query as QueryPatch, ...patch }
		for (const key of Object.keys(query)) {
			const value = query[key]
			if (value === undefined || value === '' || (Array.isArray(value) && !value.length)) delete query[key]
		}
		return replace ? router.replace({ query }) : router.push({ query })
	}

	const search = ref(q.value)
	let searchTimer: ReturnType<typeof setTimeout> | undefined
	watch(search, (v) => {
		clearTimeout(searchTimer)
		searchTimer = setTimeout(() => {
			if (v.trim() !== q.value) setFilters({ q: v.trim() || undefined }, true)
		}, 250)
	})
	onScopeDispose(() => clearTimeout(searchTimer))
	watch(q, (v) => {
		if (!v && route.query.recursive === 'false') setFilters({ recursive: undefined }, true)
		if (v !== search.value.trim()) {
			clearTimeout(searchTimer)
			search.value = v
		}
	})

	/** Old links filtered with type=, tag= and match=; they now become search filters. */
	watch([() => route.query, o.tags.loaded], () => {
		const raw = route.query.tag
		const tagList = (Array.isArray(raw) ? raw : [raw]).filter((v): v is string => typeof v === 'string' && v.length > 0)
		const legacyType = typeValues.find(v => v === route.query.type)
		if (!tagList.length && !route.query.type && !route.query.match) return
		if (tagList.length && !o.tags.loaded.value) return
		const names = tagList.map(id => o.tags.byId.value.get(id)?.name).filter((n): n is string => !!n)
		const filters: SearchFilter[] = [
			...(legacyType ? [{ key: 'type', op: ':' as const, negated: false, values: [legacyType] }] : []),
			...(route.query.match === 'any' && names.length > 1
				? [{ key: 'tag', op: ':' as const, negated: false, values: names }]
				: names.map(name => ({ key: 'tag', op: ':' as const, negated: false, values: [name] }))),
		]
		const next = [q.value, ...filters.map(formatSearchFilter)].filter(Boolean).join(' ')
		setFilters({ q: next || undefined, tag: undefined, type: undefined, match: undefined }, true)
	}, { immediate: true })

	const includeSubfoldersFilter = computed({
		get: () => includeSubfolders.value,
		set: (v: boolean | 'indeterminate') => {
			const on = v !== false
			setFilters({ recursive: on === !!q.value ? undefined : String(on) })
		},
	})

	const parsed = ref<SearchQueryResult & { q: string }>({ q: '', parts: [], problems: [] })
	let parseSeq = 0
	async function parse(text: string) {
		const seq = ++parseSeq
		const result = text
			? await Api.parseSearchQuery({ query: { q: text } }).then(r => r.data, () => ({ parts: [], problems: [] }))
			: { parts: [], problems: [] }
		if (seq === parseSeq) parsed.value = { q: text, ...result }
	}
	watch(q, v => parse(v), { immediate: true })
	const filterParts = computed(() => parsed.value.parts.filter(p => p.kind === 'filter'))

	function problemText(problem: SearchProblem) {
		return te(`searchErrors.${problem.code}`) ? t(`searchErrors.${problem.code}`, problem.args) : problem.message
	}

	function chipLabel(part: SearchPart) {
		if (part.problem) return parsed.value.q.slice(part.start, part.start + part.length)
		const name = part.property === 'field' ? part.label ?? part.key : t(`search.property.${part.property}`)
		const values = part.property === 'type' ? part.values.map(v => t(`files.type.${v.toLowerCase()}`)) : part.values
		if (!values.length) return t(part.negated ? 'search.chip.none' : 'search.chip.any', { name })
		if (part.op !== ':') return `${name} ${part.op} ${values[0]}`
		return t(part.negated ? 'search.chip.not' : 'search.chip.is', { name, values: values.join(', ') })
	}

	function removePart(part: SearchPart) {
		clearTimeout(searchTimer)
		search.value = removeSearchParts(parsed.value.q, [part])
		setFilters({ q: search.value || undefined })
	}

	function clearFilters() {
		clearTimeout(searchTimer)
		search.value = ''
		setFilters({ q: undefined, recursive: undefined })
	}

	/** The list query for the current view, without a cursor. */
	const query = computed<FileListQuery>(() => ({
		q: q.value || undefined,
		sort: sort.value === 'newest' ? undefined : sort.value,
		folder: folderId.value ?? (recursive.value ? undefined : 'root'),
		recursive: (folderId.value && recursive.value) || undefined,
	}))
	/** Changes when the files matching the view change, but not for a re-sort. */
	const matchKey = computed(() => JSON.stringify([q.value, recursive.value]))

	return {
		folderId,
		searching: computed(() => !!q.value),
		filtered,
		recursive,
		includeSubfolders,
		includeSubfoldersFilter,
		sort,
		sortOptions,
		search,
		parsed,
		parse,
		filterParts,
		problemText,
		chipLabel,
		removePart,
		clearFilters,
		setFilters,
		query,
		matchKey,
	}
}
