import type { Ref } from 'vue'
import * as Api from '~/api/generated'

const perGroup = 5
const filesShown = 8
const contentsShown = 6
const contentsMinLength = 3
const spaces = /\s+/g
const leadLength = 40

/**
 * Whether a query has a search word of three letters or digits, enough to look for files found only by their text
 * apart. Filters, left-out words and punctuation don't count.
 */
export function searchesContents(term: string) {
	return searchQueryWords(term).flatMap(textWords).some(w => w.length >= contentsMinLength)
}

/**
 * The best match of a file beyond its name (a tag, field or attachment text), on one line, with at most a few words
 * before the first matched one so it stays in view. For a search of filters only, the server puts the field a filter
 * matched first.
 */
export function snippetMatch(f: FileItem): SearchMatch | undefined {
	const match = f.matches?.find(m => m.kind !== 'name')
	if (!match) return undefined
	const parts = match.parts.map(p => ({ ...p, text: p.text.replace(spaces, ' ') }))
	const first = parts.findIndex(p => p.hit)
	if (first > 0) {
		const before = parts.slice(0, first).map(p => p.text).join('')
		if (before.length > leadLength) {
			const cut = before.slice(-leadLength)
			const space = cut.trimEnd().indexOf(' ')
			parts.splice(0, first, { text: `…${space >= 0 ? cut.slice(space + 1) : cut}`, hit: false })
		}
	}
	return { ...match, parts }
}

/** A match as plain text, such as "Document text: …the invoice total…". */
export function snippetText(match: SearchMatch, label: (m: SearchMatch) => string) {
	return `${label(match)}: ${match.parts.map(p => p.text).join('').trim()}`
}

/**
 * What the search palette finds for a term: files and shared links from the server, and the person's folders, tags,
 * workflows, connections, upload requests and fields matched by name from shared lists. Every list is the signed-in
 * person's own, as the API returns it. Once the search has a word of three characters, files come in two requests
 * the server splits without overlap: those found only by their text (In file contents), and the rest.
 */
export function usePaletteSearch(term: Ref<string>) {
	const { t, te } = useI18n()
	const folders = useFolders()
	const tags = useTags()
	const fields = useFields()
	const connections = useConnections()
	const workflows = useSharedCache('palette-workflows', async () => (await Api.listWorkflows()).data.items, (): WorkflowItem[] => [])
	const uploadLinks = useSharedCache('palette-upload-links', async () => (await Api.listUploadLinks({ query: { limit: 200 } })).data.items, (): UploadLink[] => [])

	const found = ref<{ id: number, q: string, items: FileItem[], total: number | null }>({ id: 0, q: '', items: [], total: null })
	const inContents = ref<{ id: number, items: FileItem[] | null, total: number | null }>({ id: 0, items: null, total: null })
	const invalid = ref<string | null>(null)
	const loading = ref(false)
	const contentsLoading = ref(false)
	const failed = ref<{ id: number, files: boolean, contents: boolean }>({ id: 0, files: false, contents: false })
	const shares = ref<Api.ShareListItem[]>([])
	let searchId = 0
	let fileSeq = 0
	let contentSeq = 0
	let shareSeq = 0
	let fileRequest: AbortController | undefined
	let contentRequest: AbortController | undefined
	let shareRequest: AbortController | undefined

	function quiet(load: () => Promise<void>) {
		load().catch(() => {})
	}

	/** Lists without live updates are fetched again each time a search starts; the rest load once. */
	function prepare() {
		quiet(folders.ensure)
		quiet(tags.ensure)
		quiet(fields.ensure)
		quiet(connections.refresh)
		quiet(workflows.refresh)
		quiet(uploadLinks.refresh)
	}

	async function searchFiles(q: string, id: number, split: boolean) {
		const mine = ++fileSeq
		fileRequest?.abort()
		const controller = fileRequest = new AbortController()
		loading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'best', ...(split ? { only: 'other' } : {}), limit: filesShown }, signal: controller.signal })
			if (mine !== fileSeq) return
			found.value = { id, q, items: page.items, total: page.total ?? page.items.length }
			invalid.value = null
		}
		catch (e) {
			if (mine !== fileSeq) return
			found.value = { id, q, items: [], total: null }
			const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
			invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
			if (!invalid.value) failed.value = { ...failed.value, id, files: true }
		}
		finally {
			if (mine === fileSeq) loading.value = false
		}
	}

	async function searchContents(q: string, id: number) {
		const mine = ++contentSeq
		contentRequest?.abort()
		const controller = contentRequest = new AbortController()
		contentsLoading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'newest', only: 'contents', limit: contentsShown }, signal: controller.signal })
			if (mine === contentSeq) inContents.value = { id, items: page.items, total: page.total ?? page.items.length }
		}
		catch {
			if (mine === contentSeq) {
				inContents.value = { id, items: null, total: null }
				failed.value = { ...failed.value, id, contents: true }
			}
		}
		finally {
			if (mine === contentSeq) contentsLoading.value = false
		}
	}

	async function searchShares(q: string) {
		const mine = ++shareSeq
		shareRequest?.abort()
		const controller = shareRequest = new AbortController()
		try {
			const { data: page } = await Api.listShares({ query: { q, state: 'all', limit: perGroup }, signal: controller.signal })
			if (mine === shareSeq) shares.value = page.items
		}
		catch {
			if (mine === shareSeq) shares.value = []
		}
	}

	watch(term, (q, previous) => {
		fileSeq++
		contentSeq++
		fileRequest?.abort()
		contentRequest?.abort()
		contentsLoading.value = false
		const id = ++searchId
		failed.value = { id, files: false, contents: false }
		if (!q) {
			shareSeq++
			shareRequest?.abort()
			found.value = { id, q: '', items: [], total: null }
			shares.value = []
			invalid.value = null
			loading.value = false
			return
		}
		if (!previous) prepare()
		const split = searchesContents(q)
		searchFiles(q, id, split)
		if (split) searchContents(q, id)
		searchShares(q)
	})

	onScopeDispose(() => {
		fileRequest?.abort()
		contentRequest?.abort()
		shareRequest?.abort()
	})

	const q = computed(() => term.value)
	const split = computed(() => searchesContents(found.value.q))
	/** The contents answer for the search the files show, if it came; both groups always show the same search. */
	const apart = computed(() => split.value && inContents.value.id === found.value.id ? inContents.value : null)
	return {
		files: computed(() => found.value.items),
		contents: computed(() => apart.value?.items ?? []),
		searched: computed(() => found.value.q),
		total: computed(() => {
			if (!split.value) return found.value.total
			const other = found.value.total
			const contents = apart.value?.total
			return other === null || contents === null || contents === undefined ? null : other + contents
		}),
		/**
		 * The search may have more than the groups show: a request failed, or the contents request hasn't answered. Not
		 * for a search the server can't run, which shows why instead.
		 */
		partial: computed(() => !invalid.value && ((failed.value.id === found.value.id && failed.value.files) || (split.value && !apart.value?.items))),
		/** A request failed for a reason other than the search itself, such as the connection. */
		failed: computed(() => failed.value.id === found.value.id && (failed.value.files || failed.value.contents)),
		invalid,
		loading: computed(() => loading.value || (contentsLoading.value && !found.value.items.length)),
		shares,
		folders: computed(() => matchByName(folders.folders.value, q.value, f => f.name, perGroup)),
		tags: computed(() => matchByName(tags.tags.value, q.value, tag => tag.name, perGroup)),
		workflows: computed(() => matchByName(workflows.value.value, q.value, w => w.name, perGroup)),
		connections: computed(() => matchByName(connections.connections.value, q.value, c => c.name, perGroup, c => [connections.typeName(c.typeId)])),
		uploadRequests: computed(() => matchByName(uploadLinks.value.value, q.value, l => l.title, perGroup)),
		fields: computed(() => matchByName(fields.fields.value, q.value, f => f.label, perGroup, f => [f.key])),
		typeName: connections.typeName,
	}
}
