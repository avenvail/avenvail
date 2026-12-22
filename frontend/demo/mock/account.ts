import type { HttpHandler } from 'msw'
import type { DemoStore } from './store'
import { http } from 'msw'
import { fromDate } from '@internationalized/date'
import * as H from '~/api/generated/msw.gen'
import { on, origin, Problem, problemResponse, unavailable } from './http'
import { supportedTimeZone } from './workflowDates'

/**
 * Account, admin and import pages open with plausible data, and the settings layout shows them turned off
 * (demoSettingsAccess). Anything that would sign in, create credentials or reach another server answers "not available".
 */
export function accountHandlers(store: DemoStore): HttpHandler[] {
	const me = () => store.state.me
	return [
		on(H.handleListTimeZones, () => {
			const now = new Date()
			const items = ['UTC', ...Intl.supportedValuesOf('timeZone')].map(id => ({ id, offsetMinutes: fromDate(now, id).offset / 60000 }))
			return { items, defaultTimeZone: me().defaultTimeZone, defaultTimeZoneSource: me().defaultTimeZone === 'UTC' ? 'fallback' : 'server' } as const
		}),
		on(H.handleSetTimeZone, async ({ request }) => {
			const { timeZone, onlyIfUnset } = await request.json()
			if (timeZone && !supportedTimeZone(timeZone)) throw new Problem(400, 'time_zone_invalid', 'Choose a supported IANA time zone.')
			if (onlyIfUnset && !me().timeZoneNoticePending) throw new Problem(409, 'time_zone_already_set', 'Your time zone preference has already been saved.')
			me().timeZone = timeZone || null
			me().timeZoneNoticePending = false
			store.changed('account.changed')
			return undefined
		}),
		on(H.handleGetSignInOptions, () => ({ passwordLogin: true, sso: null, proxyError: null })),
		on(H.handleGetSignInMethods, () => ({ hasPassword: true, passwordLogin: true, sso: null })),
		on(H.handleGetSsoConfiguration, () => ({ enabled: false, callbackUrl: `${origin()}/api/v1/auth/sso/callback`, displayName: null, issuer: null })),
		on(H.handleGetTrustedHeaderConfiguration, () => ({
			enabled: false,
			fromTrustedProxy: false,
			peerAddress: null,
			headerUser: null,
			userHeader: 'Remote-User',
			groupsHeader: null,
			trustedProxies: [],
			autoCreateUsers: false,
			allowedGroups: [],
			adminGroups: [],
			logoutUrl: null,
			disablePasswordLogin: false,
		})),
		on(H.handleGetTwoFactorStatus, () => ({ enabled: false, recoveryCodesLeft: 0, available: true })),
		on(H.handleListPasskeys, () => ({ items: [] })),
		on(H.handleGetLinkPreviewSettings, () => ({ enabled: true, title: null, description: null, siteName: null, color: null })),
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
			timeZone: me().timeZone,
		}] })),
		on(H.handleListAuditLog, () => ({ items: [] })),
		on(H.handleListImports, () => []),
		on(H.handleGetImportCapabilities, () => ({ sources: ['folder', 'zipline', 'xbackbone'].map(kind => ({ kind, available: true })), roots: ['/imports'], maxFileBytes: store.state.instance.maxUploadBytes })),
		on(H.handleGetJobOverview, () => ({ counts: { queued: 0, running: 0, failed: 0 }, recurring: [] })),
		on(H.handleListJobs, () => ({ items: [] })),
		on(H.handleListProcessorSettings, () => [
			{ id: 'avenvail.documents.text', name: 'Document text', description: '', enabled: true, enabledByDefault: true, maxInputBytes: 100 * 1024 * 1024, maxInputLimit: 100 * 1024 * 1024, customized: false, needs: null, connected: true, connectionChoice: false, connectionId: null, needsKey: null },
			{ id: 'avenvail.images.thumbnails', name: 'Image thumbnails', description: '', enabled: true, enabledByDefault: true, maxInputBytes: null, maxInputLimit: null, customized: false, needs: null, connected: true, connectionChoice: false, connectionId: null, needsKey: null },
			{ id: 'avenvail.documents.pdf-thumbnail', name: 'PDF thumbnails', description: '', enabled: true, enabledByDefault: true, maxInputBytes: 100 * 1024 * 1024, maxInputLimit: 100 * 1024 * 1024, customized: false, needs: null, connected: true, connectionChoice: false, connectionId: null, needsKey: null },
			{ id: 'avenvail.media.facts', name: 'Media details', description: '', enabled: true, enabledByDefault: true, maxInputBytes: 4 * 1024 ** 3, maxInputLimit: 4 * 1024 ** 3, customized: false, needs: 'Media processing', connected: true, connectionChoice: false, connectionId: null, needsKey: 'media@1' },
			{ id: 'avenvail.media.poster', name: 'Video thumbnails', description: '', enabled: true, enabledByDefault: true, maxInputBytes: 4 * 1024 ** 3, maxInputLimit: 4 * 1024 ** 3, customized: false, needs: 'Media processing', connected: true, connectionChoice: false, connectionId: null, needsKey: 'media@1' },
		]),
		on(H.handleGetProcessorStatus, () => {
			const files = store.liveFiles().map(f => f.detail.mimeType)
			const count = (match: (m: string) => boolean) => files.filter(match).length
			const status = (id: string, n: number, bytesPerFile: number) => ({ id, succeeded: n, waiting: 0, failed: 0, skipped: 0, outputFiles: n, outputBytes: n * bytesPerFile, pending: [], waitingForConnection: 0, needsSetup: 0, unknownDuration: 0 })
			return [
				status('avenvail.documents.text', count(m => m === 'application/pdf' || m.startsWith('text/') || m.includes('officedocument')), 6 * 1024),
				status('avenvail.images.thumbnails', count(m => m.startsWith('image/')), 40 * 1024),
				status('avenvail.documents.pdf-thumbnail', count(m => m === 'application/pdf'), 40 * 1024),
				status('avenvail.media.facts', count(m => m.startsWith('video/') || m.startsWith('audio/')), 0),
				status('avenvail.media.poster', count(m => m === 'video/mp4' || m === 'video/webm'), 60 * 1024),
			]
		}),
		on(H.handleListAssistantTokens, () => []),
		on(H.handleGetAssistantStatus, () => ({ enabled: false, endpointUrl: `${origin()}/mcp`, canChange: false, scopes: ['files:read'] })),
		on(H.handleGetSourceCode, () => ({ license: 'AGPL-3.0-or-later', url: 'https://github.com/avenvail/avenvail' })),
		// Everything else under /api/ (sign-in, tokens, users, imports, storage tests...) is off in the demo.
		http.all(`${origin()}/api/*`, () => problemResponse(unavailable())),
	]
}
