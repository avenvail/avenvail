import type { Ref } from 'vue'
import * as Api from '~/api/generated'

const perGroup = 5
const filesShown = 8
const contentsShown = 6
const filesAsked = 16
const contentsMinLength = 3
const spaces = /\s+/g
const leadLength = 40

/** Whether a file was found only by its attachment text, such as a document's text or OCR, not by its name, tags or fields. */
export function foundInContents(f: FileItem, term: string) {
	const kinds = f.matchedIn ?? []
	if (!kinds.includes('attachment') || kinds.some(k => k !== 'attachment')) return false
	if (!f.matches?.some(m => m.kind === 'attachment')) return false
	const name = normalizeText(f.name)
	return !searchQueryWords(term).flatMap(textWords).some(w => name.includes(w))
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
			const space = cut.indexOf(' ')
			parts.splice(0, first, { text: `…${space >= 0 ? cut.slice(space + 1) : cut}`, hit: false })
		}
	}
	return { ...match, parts }
}

/** The best match of a file beyond its name as plain text, such as "Document text: …the invoice total…". */
export function snippetText(f: FileItem, label: (m: SearchMatch) => string) {
	const match = snippetMatch(f)
	if (!match) return undefined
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
	const foundFor = ref('')
	const inContents = ref<{ q: string, items: FileItem[] | null }>({ q: '', items: null })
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

	async function searchFiles(q: string) {
		const mine = ++fileSeq
		fileRequest?.abort()
		const controller = fileRequest = new AbortController()
		loading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'best', limit: filesAsked }, signal: controller.signal })
			if (mine !== fileSeq) return
			found.value = page.items
			foundFor.value = q
			total.value = page.total ?? page.items.length
			invalid.value = null
		}
		catch (e) {
			if (mine !== fileSeq) return
			found.value = []
			foundFor.value = q
			total.value = null
			const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
			invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
		}
		finally {
			if (mine === fileSeq) loading.value = false
		}
	}

	/** Files whose words matched only in their text, asked for apart so that many name matches can't crowd them out. */
	async function searchContents(q: string) {
		const mine = ++contentSeq
		contentRequest?.abort()
		if (q.length < contentsMinLength) return
		const controller = contentRequest = new AbortController()
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'best', only: 'contents', limit: contentsShown }, signal: controller.signal })
			if (mine === contentSeq) inContents.value = { q, items: page.items }
		}
		catch {
			if (mine === contentSeq) inContents.value = { q, items: null }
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
			foundFor.value = ''
			total.value = null
			inContents.value = { q: '', items: null }
			shares.value = []
			invalid.value = null
			loading.value = false
			return
		}
		if (!previous) prepare()
		searchFiles(q)
		searchContents(q)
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
		if (shown.length < contentsMinLength) return []
		const apart = inContents.value
		return apart.q === shown && apart.items ? apart.items : found.value.filter(f => foundInContents(f, shown)).slice(0, contentsShown)
	})
	return {
		files: computed(() => {
			const shown = foundFor.value
			if (shown.length < contentsMinLength) return found.value.slice(0, filesShown)
			const apart = new Set(contents.value.map(f => f.id))
			return found.value.filter(f => !apart.has(f.id) && !foundInContents(f, shown)).slice(0, filesShown)
		}),
		contents,
		searched: foundFor,
		total,
		invalid,
		loading,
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
