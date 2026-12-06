export type NavDestination = 'files' | 'duplicates' | 'trash' | 'shares' | 'uploadRequests' | 'shortLinks' | 'workflows' | 'connections' | 'quarantine' | 'settings' | 'designSystem'

const prefixes: [string, NavDestination][] = [
	['/automations/connections', 'connections'],
	['/automations/quarantine', 'quarantine'],
	['/automations', 'workflows'],
	['/duplicates', 'duplicates'],
	['/trash', 'trash'],
	['/shares', 'shares'],
	['/upload-requests', 'uploadRequests'],
	['/short-links', 'shortLinks'],
	['/settings', 'settings'],
	['/design-system', 'designSystem'],
]

export function navDestination(path: string): NavDestination | null {
	if (path === '/') return 'files'
	for (const [prefix, destination] of prefixes) {
		if (path === prefix || path.startsWith(`${prefix}/`)) return destination
	}
	return null
}

export interface NavPage {
	destination: NavDestination
	/** An i18n key. */
	label: string
	icon: string
	to: string
}

/** The sidebar's sections, also offered as pages in search. */
export const navSections: { label: string, pages: NavPage[] }[] = [
	{
		label: 'nav.library',
		pages: [
			{ destination: 'files', label: 'nav.files', icon: 'i-lucide-files', to: '/' },
			{ destination: 'duplicates', label: 'nav.duplicates', icon: 'i-lucide-copy', to: '/duplicates' },
			{ destination: 'trash', label: 'nav.trash', icon: 'i-lucide-trash-2', to: '/trash' },
		],
	},
	{
		label: 'nav.sharing',
		pages: [
			{ destination: 'shares', label: 'nav.shares', icon: 'i-lucide-link', to: '/shares' },
			{ destination: 'uploadRequests', label: 'nav.uploadRequests', icon: 'i-lucide-inbox', to: '/upload-requests' },
			{ destination: 'shortLinks', label: 'nav.shortLinks', icon: 'i-lucide-link-2', to: '/short-links' },
		],
	},
	{
		label: 'nav.automation',
		pages: [
			{ destination: 'workflows', label: 'nav.workflows', icon: 'i-lucide-workflow', to: '/automations' },
			{ destination: 'connections', label: 'nav.connections', icon: 'i-lucide-plug', to: '/automations/connections' },
			{ destination: 'quarantine', label: 'nav.quarantine', icon: 'i-lucide-shield-alert', to: '/automations/quarantine' },
		],
	},
]
