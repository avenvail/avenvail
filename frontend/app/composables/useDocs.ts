export function useDocs() {
  const { docsUrl } = useRuntimeConfig().public
  return (path = '/') => `${String(docsUrl).replace(/\/$/, '')}${path}`
}
