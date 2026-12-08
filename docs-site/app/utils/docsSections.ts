export interface NavItem {
	title: string
	path: string
	icon?: string
	page?: false
	active?: boolean
	children?: NavItem[]
	[key: string]: unknown
}

export type DocsGroup
	= | { dir: string, link?: boolean }
		| { title: string, pages: string[] }

export interface DocsSection {
	id: string
	title: string
	description: string
	icon: string
	to: string
	overview?: string
	groups: DocsGroup[]
}

export const docsSections: DocsSection[] = [
	{
		id: 'use',
		title: 'Use Avenvail',
		description: 'Install, upload from ShareX, and organize, search and share your library.',
		icon: 'i-lucide-folder',
		to: '/getting-started',
		groups: [{ dir: '/getting-started' }, { dir: '/library' }],
	},
	{
		id: 'automate',
		title: 'Automate',
		description: 'Workflows that process uploads and organize your library, and guides to build them.',
		icon: 'i-lucide-workflow',
		to: '/automations',
		groups: [{ dir: '/automations' }, { dir: '/guides', link: true }],
	},
	{
		id: 'self-host',
		title: 'Self-host',
		description: 'Configuration, HTTPS, backups, users, sign-in, imports and troubleshooting.',
		icon: 'i-lucide-server',
		to: '/self-hosting',
		overview: '/self-hosting',
		groups: [
			{
				title: 'Run your server',
				pages: ['/self-hosting/configuration', '/self-hosting/reverse-proxy', '/self-hosting/digitalocean', '/self-hosting/backups', '/self-hosting/processing', '/self-hosting/troubleshooting'],
			},
			{
				title: 'Users and sign-in',
				pages: ['/self-hosting/users', '/self-hosting/single-sign-on', '/self-hosting/two-factor-and-passkeys'],
			},
			{
				title: 'Bring files in',
				pages: ['/self-hosting/importing', '/self-hosting/import-from-zipline', '/self-hosting/import-from-xbackbone', '/self-hosting/watched-folders'],
			},
		],
	},
	{
		id: 'integrations',
		title: 'Integrations',
		description: 'Connections to outside services, AI steps, OCR and the media worker.',
		icon: 'i-lucide-plug',
		to: '/integrations',
		overview: '/integrations',
		groups: [{ dir: '/connections' }, { dir: '/ai' }, { dir: '/ocr' }, { dir: '/media' }],
	},
	{
		id: 'reference',
		title: 'Reference',
		description: 'The HTTP API, limits and errors, live updates and every workflow step.',
		icon: 'i-lucide-library',
		to: '/reference',
		groups: [{ dir: '/reference' }],
	},
	{
		id: 'contribute',
		title: 'Contribute',
		description: 'Run Avenvail from source, write plugins and improve these docs.',
		icon: 'i-lucide-code',
		to: '/contribute',
		overview: '/contribute',
		groups: [{ dir: '/development' }],
	},
]

const collapseAbove = 12

function normalize(path: string) {
	return path.replace(/\/$/, '') || '/'
}

function within(path: string, dir: string) {
	return path === dir || path.startsWith(`${dir}/`)
}

function flatten(items: NavItem[] | undefined): NavItem[] {
	return (items ?? []).flatMap(item => item.children?.length ? flatten(item.children) : [item])
}

function findDir(navigation: NavItem[] | undefined, dir: string) {
	return navigation?.find(item => item.path === dir && item.children)
}

function findPage(navigation: NavItem[] | undefined, path: string) {
	return flatten(navigation).find(item => item.path === path)
}

function groupPages(group: DocsGroup, navigation: NavItem[] | undefined): NavItem[] {
	if ('dir' in group) return flatten(findDir(navigation, group.dir)?.children)
	return group.pages.flatMap(path => findPage(navigation, path) ?? [])
}

export function sectionOf(path: string): DocsSection | undefined {
	const current = normalize(path)
	return docsSections.find(section =>
		section.overview === current
		|| section.groups.some(group => 'dir' in group ? within(current, group.dir) : group.pages.includes(current)))
}

export function sectionPages(section: DocsSection, navigation: NavItem[] | undefined): NavItem[] {
	const overview = section.overview && findPage(navigation, section.overview)
	return [...(overview ? [overview] : []), ...section.groups.flatMap(group => groupPages(group, navigation))]
}

export function sectionNavigation(section: DocsSection, navigation: NavItem[] | undefined, path: string): NavItem[] {
	const current = normalize(path)
	const items: NavItem[] = section.groups.flatMap((group): NavItem[] => {
		if ('dir' in group) {
			const dir = findDir(navigation, group.dir)
			if (!dir) return []
			if (group.link) return [{ title: dir.title, path: dir.path, active: within(current, dir.path) }]
			return [{ title: dir.title, path: dir.path, children: dir.children }]
		}
		const children = groupPages(group, navigation)
		return children.length ? [{ title: group.title, path: children[0]!.path, children }] : []
	})
	const overview = section.overview && findPage(navigation, section.overview)
	const groups = items.filter(item => item.children)
	const all = [...(overview ? [{ ...overview, title: 'Overview' }] : []), ...items]
	if (!overview && items.length === 1 && groups.length === 1) return groups[0]!.children!
	return all
}

export function collapsesGroups(section: DocsSection, navigation: NavItem[] | undefined) {
	return sectionPages(section, navigation).length > collapseAbove
}

export function surroundOf(path: string, navigation: NavItem[] | undefined): [NavItem | null, NavItem | null] {
	const current = normalize(path)
	const section = sectionOf(current)
	const pages = section
		? sectionPages(section, navigation)
		: flatten(navigation?.find(item => within(current, item.path))?.children)
	const index = pages.findIndex(item => item.path === current)
	if (index < 0) return [null, null]
	return [pages[index - 1] ?? null, pages[index + 1] ?? null]
}
