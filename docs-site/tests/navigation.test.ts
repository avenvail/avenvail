import assert from 'node:assert/strict'
import { test } from 'node:test'
import type { NavItem } from '../app/utils/docsNavigation.ts'
import { groupOf, sidebarNavigation, surroundOf } from '../app/utils/docsNavigation.ts'

const page = (path: string): NavItem => ({ title: path, path })
const navigation: NavItem[] = [
	{ title: 'Automations', path: '/automations', children: [page('/automations'), page('/automations/editor')] },
	{ title: 'Guides', path: '/guides', children: [page('/guides'), page('/guides/receipts')] },
	{ title: 'Comparisons', path: '/comparisons', children: [page('/comparisons'), page('/comparisons/zipline')] },
]

test('comparisons are left out of the sidebar', () => {
	assert.deepEqual(sidebarNavigation(navigation).map(item => item.path), ['/automations', '/guides'])
})

test('groupOf finds the group holding a page, ignoring a trailing slash', () => {
	assert.equal(groupOf('/guides/receipts/', navigation)?.path, '/guides')
	assert.equal(groupOf('/automations', navigation)?.path, '/automations')
	assert.equal(groupOf('/', navigation), undefined)
	assert.equal(groupOf('/guidesx', navigation), undefined)
})

test('previous and next follow the sidebar across groups', () => {
	assert.deepEqual(surroundOf('/automations/editor', navigation).map(item => item?.path), ['/automations', '/guides'])
	assert.deepEqual(surroundOf('/guides/receipts', navigation).map(item => item?.path), ['/guides', undefined])
})

test('previous and next on a comparison stay within the comparisons', () => {
	assert.deepEqual(surroundOf('/comparisons', navigation).map(item => item?.path), [undefined, '/comparisons/zipline'])
})

test('pages with a section are grouped under it in the sidebar, keeping their order and paths', () => {
	const selfHosting: NavItem[] = [{
		title: 'Self-hosting',
		path: '/self-hosting',
		children: [
			page('/self-hosting'),
			{ ...page('/self-hosting/unraid'), section: 'Install on a platform' },
			{ ...page('/self-hosting/casaos'), section: 'Install on a platform' },
			{ ...page('/self-hosting/users'), section: 'Users and sign-in' },
			page('/self-hosting/troubleshooting'),
		],
	}]
	const [group] = sidebarNavigation(selfHosting)
	assert.deepEqual(group!.children!.map(item => [item.title, item.children?.map(child => child.path)]), [
		['/self-hosting', undefined],
		['Install on a platform', ['/self-hosting/unraid', '/self-hosting/casaos']],
		['Users and sign-in', ['/self-hosting/users']],
		['/self-hosting/troubleshooting', undefined],
	])
	assert.equal(groupOf('/self-hosting/unraid', sidebarNavigation(selfHosting))?.path, '/self-hosting')
	assert.deepEqual(surroundOf('/self-hosting/users', selfHosting).map(item => item?.path), ['/self-hosting/casaos', '/self-hosting/troubleshooting'])
})
