import * as Api from '~/api/generated'

export function useTags() {
	const { value: tags, loaded, refresh, ensure } = useSharedCache('tags', async () => (await Api.listTags()).data.items, (): Tag[] => [])

	const byId = computed(() => new Map(tags.value.map(tag => [tag.id, tag])))

	return { tags, loaded, refresh, ensure, byId }
}
