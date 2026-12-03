export default defineNuxtPlugin(() => {
  const live = liveConnection()!
  const me = useState<Me | null>('me', () => null)
  watch(() => me.value?.id, (id, previous) => {
    if (previous && id !== previous) live.stop()
    if (id) live.start()
  }, { immediate: true })
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible' && live.state === 'open') live.resync()
  })
  window.addEventListener('online', () => {
    if (live.state === 'open') live.resync()
  })
})
