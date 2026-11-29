export function useTags() {
  const tags = useState<Tag[]>('tags', () => [])

  async function refresh() {
    tags.value = (await api<{ items: Tag[] }>('/api/v1/tags')).items
  }

  const byId = computed(() => new Map(tags.value.map(tag => [tag.id, tag])))

  return { tags, refresh, byId }
}
