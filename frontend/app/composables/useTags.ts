import * as Api from '~/api/generated'

export function useTags() {
	const tags = useState<Tag[]>('tags', () => [])
	const loaded = useState('tags-loaded', () => false)

	async function refresh() {
		tags.value = (await Api.listTags()).data.items
		loaded.value = true
	}

	const byId = computed(() => new Map(tags.value.map(tag => [tag.id, tag])))

	return { tags, loaded, refresh, byId }
}
