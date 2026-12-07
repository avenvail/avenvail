import type { HttpHandler } from 'msw'
import type { DemoStore } from './store'
import { http } from 'msw'
import * as H from '~/api/generated/msw.gen'
import { on, origin, problemResponse, unavailable } from './http'

/**
 * Account, admin and import pages open with plausible data, and the settings layout shows them turned off
 * (demoSettingsAccess). Anything that would sign in, create credentials or reach another server answers "not available".
 */
export function accountHandlers(store: DemoStore): HttpHandler[] {
	const me = () => store.state.me
	return [
		on(H.handleGetSignInOptions, () => ({ passwordLogin: true, sso: null })),
		on(H.handleGetSignInMethods, () => ({ hasPassword: true, passwordLogin: true, sso: null })),
		on(H.handleGetSsoConfiguration, () => ({
			enabled: false,
			callbackUrl: `${origin()}/api/v1/auth/sso/callback`,
			signInUrl: `${origin()}/api/v1/auth/sso/start`,
			displayName: null,
			authority: null,
			clientId: null,
			clientSecretSet: false,
			scopes: [],
			autoCreateUsers: false,
			allowedGroups: [],
			passwordLogin: true,
			linkedUsers: 0,
		})),
		on(H.handleGetTwoFactorStatus, () => ({ enabled: false, recoveryCodesLeft: 0, available: true })),
		on(H.handleListPasskeys, () => ({ items: [] })),
		on(H.handleGetIdentityConfirmation, () => undefined),
		on(H.handleListTokens, () => []),
		on(H.handleListUsers, () => ({ items: [{
			id: me().id,
			userName: me().name,
			role: me().role,
			status: 'active' as const,
			createdAt: store.state.folders[0]?.createdAt ?? store.now(),
			lastSignInAt: store.now(),
			setupLinkExpiresAt: null,
			fileCount: store.liveFiles().length,
			storageBytes: store.liveFiles().reduce((sum, f) => sum + f.detail.size, 0),
			sso: false,
			twoFactor: false,
			passkeys: 0,
		}] })),
		on(H.handleListAuditLog, () => ({ items: [] })),
		on(H.handleListImports, () => []),
		on(H.handleGetImportCapabilities, () => ({ sources: ['folder', 'zipline', 'xbackbone'].map(kind => ({ kind, available: true })), roots: ['/imports'], maxFileBytes: store.state.instance.maxUploadBytes })),
		on(H.handleGetJobOverview, () => ({ counts: { queued: 0, running: 0, failed: 0 }, recurring: [] })),
		on(H.handleListJobs, () => ({ items: [] })),
		on(H.handleGetSourceCode, () => ({ license: 'AGPL-3.0-or-later', url: 'https://github.com/avenvail/avenvail' })),
		// Everything else under /api/ (sign-in, tokens, users, imports, storage tests...) is off in the demo.
		http.all(`${origin()}/api/*`, () => problemResponse(unavailable())),
	]
}
