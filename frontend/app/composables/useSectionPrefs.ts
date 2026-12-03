const key = 'avenvail:inspector-sections'

/** Sections of the step inspector the user opened or closed, by node and section. */
export function useSectionPrefs() {
  const prefs = useState<Record<string, boolean>>('inspector-sections', () => {
    if (!import.meta.client) return {}
    try {
      return JSON.parse(localStorage.getItem(key) ?? '{}') as Record<string, boolean>
    }
    catch {
      return {}
    }
  })

  function get(id: string): boolean | undefined {
    return prefs.value[id]
  }

  function set(id: string, open: boolean) {
    prefs.value = { ...prefs.value, [id]: open }
    try {
      localStorage.setItem(key, JSON.stringify(prefs.value))
    }
    catch {}
  }

  return { get, set }
}
