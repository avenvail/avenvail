import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { AppSectionHeader, StorageCheck } from '#components'

describe('AppSectionHeader', () => {
	it('links the description to a docs page', async () => {
		const wrapper = await mountSuspended(AppSectionHeader, { props: { title: 'Users', description: 'Everyone who can sign in.', docs: '/self-hosting/users' } })
		const link = wrapper.get('[data-testid="docs-link"]')
		expect(link.attributes('href')).toBe('https://docs.avenvail.dev/self-hosting/users')
		expect(link.attributes('target')).toBe('_blank')
		expect(link.text()).toBe('Learn more')
	})

	it('uses a custom label', async () => {
		const wrapper = await mountSuspended(AppSectionHeader, { props: { title: 'API tokens', description: 'Tokens.', docs: '/reference/api', docsLabel: 'Using the API' } })
		expect(wrapper.get('[data-testid="docs-link"]').text()).toBe('Using the API')
	})

	it('shows no link without a docs path', async () => {
		const wrapper = await mountSuspended(AppSectionHeader, { props: { title: 'Tags', description: 'Rename tags.' } })
		expect(wrapper.find('[data-testid="docs-link"]').exists()).toBe(false)
	})
})

describe('StorageCheck', () => {
	it('links the configuration hint to the storage docs', async () => {
		const wrapper = await mountSuspended(StorageCheck, { props: { info: null } })
		const hrefs = wrapper.get('[data-testid="storage-config-hint"]').findAll('a').map(a => a.attributes('href'))
		expect(hrefs).toEqual([
			'https://docs.avenvail.dev/self-hosting/configuration#storage',
			'https://docs.avenvail.dev/self-hosting/backups#moving-between-local-and-s3-storage',
		])
		expect(wrapper.text()).not.toContain('README')
	})
})
