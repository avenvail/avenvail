import * as Api from '~/api/generated'

export function useFields() {
	const { value: fields, loaded, refresh, ensure } = useSharedCache('fields', async () => (await Api.listFields()).data, (): FieldDefinition[] => [])

	const byId = computed(() => new Map(fields.value.map(field => [field.id, field])))

	return { fields, loaded, refresh, ensure, byId }
}
