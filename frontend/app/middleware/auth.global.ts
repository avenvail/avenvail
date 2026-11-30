const publicPages = ['/login', '/setup', '/join']

export default defineNuxtRouteMiddleware(async (to) => {
  const setupRequired = useState<boolean | null>('setupRequired', () => null)
  if (setupRequired.value === null) {
    try {
      setupRequired.value = (await $fetch<{ required: boolean }>('/api/v1/setup')).required
    }
    catch {
      setupRequired.value = false
    }
  }
  if (setupRequired.value) return to.path === '/setup' ? undefined : navigateTo('/setup')
  if (to.path === '/setup') return navigateTo('/login')

  const me = useState<Me | null>('me', () => null)
  if (!me.value) {
    try {
      me.value = await $fetch<Me>('/api/v1/auth/me', { credentials: 'same-origin' })
    }
    catch {
      me.value = null
    }
  }
  if (!me.value && !publicPages.includes(to.path)) return navigateTo('/login')
  if (me.value && to.path === '/login') return navigateTo('/')
  if (to.meta.admin && me.value?.role !== 'admin') return navigateTo('/')
})
