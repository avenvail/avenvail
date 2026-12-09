export interface NavItem {
	title: string
	path: string
	children?: NavItem[]
	[key: string]: unknown
}

export const hiddenGroups = ['/comparisons']

function normalize(path: string) {
	return path.replace(/\/$/, '') || '/'
}

function within(path: string, dir: string) {
	return path === dir || path.startsWith(`${dir}/`)
}

function flatten(items: NavItem[] | undefined): NavItem[] {
	return (items ?? []).flatMap(item => item.children?.length ? flatten(item.children) : [item])
}

function sectioned(group: NavItem): NavItem {
	if (!group.children?.some(item => item.section)) return group
	const children: NavItem[] = []
	for (const item of group.children) {
		const section = typeof item.section === 'string' ? item.section : undefined
		const last = children.at(-1)
		if (!section) children.push(item)
		else if (last?.sectionGroup && last.title === section) last.children!.push(item)
		else children.push({ title: section, path: `${group.path}#${section.toLowerCase().replaceAll(/\W+/g, '-')}`, sectionGroup: true, children: [item] })
	}
	return { ...group, children }
}

export function sidebarNavigation(navigation: NavItem[] | undefined): NavItem[] {
	return (navigation ?? []).filter(item => !hiddenGroups.includes(item.path)).map(sectioned)
}

export function groupOf(path: string, navigation: NavItem[] | undefined): NavItem | undefined {
	const current = normalize(path)
	return navigation?.find(item => item.children?.length && within(current, item.path))
}

export function surroundOf(path: string, navigation: NavItem[] | undefined): [NavItem | null, NavItem | null] {
	const current = normalize(path)
	const group = groupOf(current, navigation)
	const pages = group && hiddenGroups.includes(group.path) ? flatten(group.children) : flatten(sidebarNavigation(navigation))
	const index = pages.findIndex(item => item.path === current)
	if (index < 0) return [null, null]
	return [pages[index - 1] ?? null, pages[index + 1] ?? null]
}
