import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { FilesFileShares } from '#components'
import * as Api from '~/api/generated'

const revokeShare = vi.mocked(Api.revokeShare) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>

function share(id: string, patch: Partial<Share> = {}): Share {
	return { id, url: `https://example.test/s/${id}`, active: true, revokedAt: null, expiresAt: null, ...patch } as Share
}

function fileWith(shares: Share[]): FileDetail {
	return { id: 'f1', name: 'a.png', shares } as unknown as FileDetail
}

const mounted: { unmount: () => void }[] = []

afterEach(() => {
	for (const wrapper of mounted.splice(0)) wrapper.unmount()
	document.body.innerHTML = ''
	revokeShare.mockReset()
})

async function mount(file: FileDetail) {
	const wrapper = await mountSuspended(FilesFileShares, { props: { file }, attachTo: document.body })
	mounted.push(wrapper)
	return wrapper
}

const urls = () => [...document.body.querySelectorAll('[data-testid="share-list"] code')].map(c => c.textContent)

describe('FilesFileShares', () => {
	it('lists the newest link first and hides revoked links until asked', async () => {
		const wrapper = await mount(fileWith([share('old'), share('gone', { active: false, revokedAt: '2026-01-01T00:00:00Z' }), share('new')]))
		expect(urls()).toEqual(['https://example.test/s/new', 'https://example.test/s/old'])

		const toggle = wrapper.findAll('button').find(b => b.attributes('aria-expanded') === 'false')!
		await toggle.trigger('click')
		expect(urls()).toEqual(['https://example.test/s/new', 'https://example.test/s/gone', 'https://example.test/s/old'])
	})

	it('says when there are no links', async () => {
		await mount(fileWith([]))
		expect(document.body.querySelector('[data-testid="share-list"]')).toBeNull()
	})

	it('revokes a link after confirming and reports the change', async () => {
		revokeShare.mockResolvedValue({})
		const link = share('s1')
		const wrapper = await mount(fileWith([link]))

		await wrapper.find('button[aria-label="Revoke link"]').trigger('click')
		await nextTick()
		const confirm = [...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Revoke')!
		confirm.click()
		await vi.waitFor(() => expect(wrapper.emitted('changed')).toHaveLength(1))

		expect(revokeShare).toHaveBeenCalledWith({ path: { id: 's1' } })
		expect(link.active).toBe(false)
		expect(link.revokedAt).toBeTruthy()
	})

	it('keeps the link active when revoking fails', async () => {
		revokeShare.mockRejectedValue(new Error('offline'))
		const link = share('s1')
		const wrapper = await mount(fileWith([link]))

		await wrapper.find('button[aria-label="Revoke link"]').trigger('click')
		await nextTick()
		;[...document.body.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Revoke')!.click()
		await vi.waitFor(() => expect(revokeShare).toHaveBeenCalled())
		await new Promise(resolve => setTimeout(resolve, 0))

		expect(link.active).toBe(true)
		expect(wrapper.emitted('changed')).toBeUndefined()
	})
})
