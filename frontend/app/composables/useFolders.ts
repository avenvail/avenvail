export function useFolders() {
  const folders = useState<Folder[]>('folders', () => [])
  const loaded = useState('folders-loaded', () => false)

  async function refresh() {
    folders.value = (await api<{ items: Folder[] }>('/api/v1/folders')).items
    loaded.value = true
  }

  async function create(name: string, parentId: string | null) {
    const folder = await api<Folder>('/api/v1/folders', { method: 'POST', body: { name, parentId } })
    await refresh()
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

  return { folders, loaded, refresh, create, byId, children, path, subtree }
}
