import * as Api from '~/api/generated'

export function useRecentNodes() {
	const ids = useState<string[]>('recent-workflow-nodes', () => [])
	const loaded = useState('recent-workflow-nodes-loaded', () => false)

	async function load() {
		if (loaded.value) return
		try {
			ids.value = (await Api.listRecentWorkflowNodes()).data.items
			loaded.value = true
		}
		catch {}
	}

	async function use(id: string) {
		ids.value = [id, ...ids.value.filter(x => x !== id)].slice(0, 8)
		try {
			ids.value = (await Api.recordRecentWorkflowNode({ body: { id } })).data.items
		}
		catch {}
	}

	return { ids, load, use }
}
