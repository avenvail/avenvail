export function useQuarantineCount() {
  const count = useState<number | null>('quarantine-count', () => null)
  let loading: Promise<void> | null = null

  function refresh() {
    loading ??= api<QuarantineItem[]>('/api/v1/quarantine')
      .then((items) => { count.value = items.length })
      .catch(() => {})
      .finally(() => { loading = null })
    return loading
  }

  return { count, refresh }
}
