export type NavDestination = 'files' | 'duplicates' | 'trash' | 'shares' | 'uploadRequests' | 'workflows' | 'connections' | 'quarantine' | 'settings' | 'designSystem'

const prefixes: [string, NavDestination][] = [
	['/automations/connections', 'connections'],
	['/automations/quarantine', 'quarantine'],
	['/automations', 'workflows'],
	['/duplicates', 'duplicates'],
	['/trash', 'trash'],
	['/shares', 'shares'],
	['/upload-requests', 'uploadRequests'],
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
