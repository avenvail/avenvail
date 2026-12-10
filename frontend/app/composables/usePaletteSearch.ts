import type { Ref } from 'vue'
import * as Api from '~/api/generated'

const perGroup = 5
const filesShown = 8
const contentsShown = 6
const filesAsked = 16
const contentsMinLength = 3
const spaces = /\s+/g
const leadLength = 40

/** Whether the search words of a query are long enough to look for files by their text apart. */
export function searchesContents(term: string) {
	return searchQueryWords(term).join(' ').length >= contentsMinLength
}

/**
 * Whether a file was found only by its attachment text, such as a document's text or OCR, not by its name, tags or
 * fields. Like the server, a quoted phrase only counts in the name as a whole.
 */
export function foundInContents(f: FileItem, term: string) {
	const kinds = f.matchedIn ?? []
	if (!kinds.includes('attachment') || kinds.some(k => k !== 'attachment')) return false
	if (!f.matches?.some(m => m.kind === 'attachment')) return false
	const name = normalizeText(f.name)
	return !searchQueryWords(term).flatMap(w => w.includes(' ') ? [normalizeText(w)] : textWords(w)).some(w => name.includes(w))
}

/**
 * The best match of a file beyond its name (a tag, field or attachment text), on one line, with at most a few words
 * before the first matched one so it stays in view.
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
 * person's own, as the API returns it.
 */
export function usePaletteSearch(term: Ref<string>) {
	const { t, te } = useI18n()
	const folders = useFolders()
	const tags = useTags()
	const fields = useFields()
	const connections = useConnections()
	const workflows = useSharedCache('palette-workflows', async () => (await Api.listWorkflows()).data.items, (): WorkflowItem[] => [])
	const uploadLinks = useSharedCache('palette-upload-links', async () => (await Api.listUploadLinks({ query: { limit: 200 } })).data.items, (): UploadLink[] => [])

	const found = ref<FileItem[]>([])
	const foundFor = ref({ id: 0, q: '' })
	const inContents = ref<{ id: number, items: FileItem[] | null }>({ id: 0, items: null })
	const contentsLoading = ref(false)
	let searchId = 0
	const total = ref<number | null>(null)
	const invalid = ref<string | null>(null)
	const loading = ref(false)
	const shares = ref<Api.ShareListItem[]>([])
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

	async function searchFiles(q: string, id: number) {
		const mine = ++fileSeq
		fileRequest?.abort()
		const controller = fileRequest = new AbortController()
		loading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'best', limit: filesAsked }, signal: controller.signal })
			if (mine !== fileSeq) return
			found.value = page.items
			foundFor.value = { id, q }
			total.value = page.total ?? page.items.length
			invalid.value = null
		}
		catch (e) {
			if (mine !== fileSeq) return
			found.value = []
			foundFor.value = { id, q }
			total.value = null
			const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
			invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
		}
		finally {
			if (mine === fileSeq) loading.value = false
		}
	}

	/** Files whose words matched only in their text, asked for apart so that many name matches can't crowd them out. */
	async function searchContents(q: string, id: number) {
		const mine = ++contentSeq
		contentRequest?.abort()
		if (!searchesContents(q)) {
			contentsLoading.value = false
			return
		}
		const controller = contentRequest = new AbortController()
		contentsLoading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'newest', only: 'contents', limit: contentsShown }, signal: controller.signal })
			if (mine === contentSeq) inContents.value = { id, items: page.items }
		}
		catch {
			if (mine === contentSeq) inContents.value = { id, items: null }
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
		if (!q) {
			fileSeq++
			contentSeq++
			shareSeq++
			fileRequest?.abort()
			contentRequest?.abort()
			shareRequest?.abort()
			found.value = []
			foundFor.value = { id: ++searchId, q: '' }
			total.value = null
			inContents.value = { id: 0, items: null }
			contentsLoading.value = false
			shares.value = []
			invalid.value = null
			loading.value = false
			return
		}
		if (!previous) prepare()
		const id = ++searchId
		searchFiles(q, id)
		searchContents(q, id)
		searchShares(q)
	})

	onScopeDispose(() => {
		fileRequest?.abort()
		contentRequest?.abort()
		shareRequest?.abort()
	})

	const q = computed(() => term.value)
	/**
	 * Both file groups show the results of one query: the one the regular page answered. Until the contents request for
	 * that query answers, or if it fails, the page's own content-only files stand in.
	 */
	const contents = computed(() => {
		const shown = foundFor.value
		if (!searchesContents(shown.q)) return []
		const apart = inContents.value
		return apart.id === shown.id && apart.items ? apart.items : found.value.filter(f => foundInContents(f, shown.q)).slice(0, contentsShown)
	})
	return {
		files: computed(() => {
			const shown = foundFor.value.q
			if (!searchesContents(shown)) return found.value.slice(0, filesShown)
			const apart = new Set(contents.value.map(f => f.id))
			return found.value.filter(f => !apart.has(f.id) && !foundInContents(f, shown)).slice(0, filesShown)
		}),
		contents,
		searched: computed(() => foundFor.value.q),
		total,
		invalid,
		loading: computed(() => loading.value || (contentsLoading.value && !found.value.length)),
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
