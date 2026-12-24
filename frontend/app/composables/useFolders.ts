import * as Api from '~/api/generated'

export function useFolders() {
	const { value: folders, loaded, refresh, ensure } = useSharedCache('folders', async () => (await Api.listFolders()).data.items, (): Folder[] => [])

	async function create(name: string, parentId: string | null) {
		const { data: folder } = await Api.createFolder({ body: { name, parentId } })
		await refresh()
		return folder
	}

	/** The folder at a path such as `Bills / 2026`, making the folders it lacks. Null when the path is empty. */
	async function createPath(text: string) {
		await ensure()
		let folder = null as Folder | null
		for (const name of text.split('/').map(part => part.trim()).filter(Boolean)) {
			const parentId: string | null = folder?.id ?? null
			folder = children(parentId).find(f => f.name.toLowerCase() === name.toLowerCase()) ?? await create(name, parentId)
		}
		return folder
	}

	const byId = computed(() => new Map(folders.value.map(f => [f.id, f])))

	function children(parentId: string | null) {
		return folders.value.filter(f => f.parentId === parentId)
	}

	function path(id: string | null): Folder[] {
		const result: Folder[] = []
		const seen = new Set<string>()
		let current = id ? byId.value.get(id) : undefined
		while (current && !seen.has(current.id)) {
			seen.add(current.id)
			result.unshift(current)
			current = current.parentId ? byId.value.get(current.parentId) : undefined
		}
		return result
	}

	function subtree(id: string): Set<string> {
		const result = new Set([id])
		const pending = [id]
		while (pending.length) {
			const next = pending.pop()!
			for (const child of children(next)) {
				if (!result.has(child.id)) {
					result.add(child.id)
					pending.push(child.id)
				}
			}
		}
		return result
	}

	return { folders, loaded, refresh, ensure, create, createPath, byId, children, path, subtree }
}
