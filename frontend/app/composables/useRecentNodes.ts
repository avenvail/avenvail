import * as Api from '~/api/generated'

export function useRecentNodes() {
	const { value: ids, ensure } = useSharedCache('recent-workflow-nodes', async () => (await Api.listRecentWorkflowNodes()).data.items, (): string[] => [])

	const load = () => ensure().catch(() => {})

	async function use(id: string) {
		ids.value = [id, ...ids.value.filter(x => x !== id)].slice(0, 8)
		try {
			ids.value = (await Api.recordRecentWorkflowNode({ body: { id } })).data.items
		}
		catch {}
	}

	return { ids, load, use }
}
