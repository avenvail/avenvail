import { demoUnavailablePath, demoUnavailableSettings } from '../../mock/pages'

// Settings that manage the server, accounts or other clients have nothing to show without one.
export default defineNuxtRouteMiddleware((to) => {
	// /settings itself opens API tokens; in the demo, open tags instead.
	if (to.path !== '/settings/tags' && to.redirectedFrom?.path.replace(/\/+$/, '') === '/settings') return navigateTo('/settings/tags', { replace: true })
	if (demoUnavailableSettings.some(page => to.path === `/settings/${page}` || to.path.startsWith(`/settings/${page}/`))) {
		return navigateTo(demoUnavailablePath, { replace: true })
	}
})
