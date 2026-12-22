import * as Api from '~/api/generated'

const publicPages = ['/login', '/setup', '/join']

export default defineNuxtRouteMiddleware(async (to) => {
	const setupRequired = useState<boolean | null>('setupRequired', () => null)
	if (setupRequired.value === null) {
		try {
			setupRequired.value = (await Api.getSetupStatus()).data.required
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
			me.value = (await Api.getMe({ onResponseError: undefined })).data
		}
		catch {
			me.value = null
		}
	}
	if (!me.value && !publicPages.includes(to.path)) {
		if (to.path === '/share-target' && import.meta.client) markSharePending(to.query)
		if (import.meta.client) rememberReturnPath(to.fullPath)
		return navigateTo('/login')
	}
	if (me.value && to.path === '/login') return navigateTo('/')
	if (me.value && to.path === '/' && import.meta.client) {
		const returnPath = takeReturnPath()
		if (returnPath && !to.query.file) return navigateTo(returnPath)
		const pendingShare = consumeSharePending()
		if (pendingShare) return navigateTo(pendingShare)
	}
	if (to.meta.admin && me.value?.role !== 'admin') return navigateTo('/')
})
