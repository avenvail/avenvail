export function useRecentNodes() {
  const ids = useState<string[]>('recent-workflow-nodes', () => [])
  const loaded = useState('recent-workflow-nodes-loaded', () => false)

  async function load() {
    if (loaded.value) return
    try {
      ids.value = (await api<{ items: string[] }>('/api/v1/workflow-nodes/recent')).items
      loaded.value = true
    }
    catch {}
  }

  async function use(id: string) {
    ids.value = [id, ...ids.value.filter(x => x !== id)].slice(0, 8)
    try {
      ids.value = (await api<{ items: string[] }>('/api/v1/workflow-nodes/recent', { method: 'POST', body: { id } })).items
    }
    catch {}
  }

  return { ids, load, use }
}
