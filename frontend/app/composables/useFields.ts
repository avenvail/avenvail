export function useFields() {
  const fields = useState<FieldDefinition[]>('fields', () => [])
  const loaded = useState('fields-loaded', () => false)

  async function refresh() {
    fields.value = await api<FieldDefinition[]>('/api/v1/fields')
    loaded.value = true
  }

  const byId = computed(() => new Map(fields.value.map(field => [field.id, field])))

  return { fields, loaded, refresh, byId }
}
