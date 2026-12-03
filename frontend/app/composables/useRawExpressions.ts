const key = 'avenvail:raw-expressions'

/** Whether bound values open as raw expressions instead of the visual editor. */
export function useRawExpressions() {
  const raw = useState('raw-expressions', () => {
    if (!import.meta.client) return false
    try {
      return localStorage.getItem(key) === 'true'
    }
    catch {
      return false
    }
  })
  return computed({
    get: () => raw.value,
    set: (value: boolean) => {
      raw.value = value
      try {
        localStorage.setItem(key, String(value))
      }
      catch {}
    },
  })
}
