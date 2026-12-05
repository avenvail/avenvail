import type { Ref } from 'vue'
import * as Api from '~/api/generated'

const perGroup = 5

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

	const files = ref<FileItem[]>([])
	const total = ref(0)
	const invalid = ref<string | null>(null)
	const loading = ref(false)
	const shares = ref<Api.ShareListItem[]>([])
	let fileSeq = 0
	let shareSeq = 0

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
		loading.value = true
		try {
			const { data: page } = await Api.listFiles({ query: { q, sort: 'best', limit: 8 } })
			if (mine !== fileSeq) return
			files.value = page.items
			total.value = page.total ?? page.items.length
			invalid.value = null
		}
		catch (e) {
			if (mine !== fileSeq) return
			files.value = []
			const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
			invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
		}
		finally {
			if (mine === fileSeq) loading.value = false
		}
	}

	async function searchShares(q: string) {
		const mine = ++shareSeq
		try {
			const { data: page } = await Api.listShares({ query: { q, state: 'all', limit: perGroup } })
			if (mine === shareSeq) shares.value = page.items
		}
		catch {
			if (mine === shareSeq) shares.value = []
		}
	}

	watch(term, (q, previous) => {
		if (!q) {
			fileSeq++
			shareSeq++
			files.value = []
			shares.value = []
			invalid.value = null
			loading.value = false
			return
		}
		if (!previous) prepare()
		searchFiles(q)
		searchShares(q)
	})

	const q = computed(() => term.value)
	return {
		files,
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
