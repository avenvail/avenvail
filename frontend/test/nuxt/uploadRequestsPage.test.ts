import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import UploadRequestsPage from '~/pages/upload-requests.vue'
import * as Api from '~/api/generated'

const listUploadLinks = vi.mocked(Api.listUploadLinks) as unknown as ReturnType<typeof vi.fn<() => Promise<unknown>>>

function link(id: string, patch: Partial<UploadLink> = {}): UploadLink {
	return {
		id, url: `https://example.test/u/${id}`, title: id, message: null, folderId: null, createdAt: '2026-12-01T00:00:00Z', expiresAt: null,
		revokedAt: null, maxFiles: null, maxFileBytes: null, maxTotalBytes: null, fileTypes: [], files: 0, arriving: 0, bytes: 0, lastUsedAt: null, active: true, ...patch,
	}
}

afterEach(() => {
	listUploadLinks.mockReset()
	document.body.innerHTML = ''
})

describe('upload requests page', () => {
	it('can revoke a request that is full while files are still arriving', async () => {
		listUploadLinks.mockResolvedValue({ data: {
			items: [
				link('busy', { maxFiles: 1, arriving: 1, active: false }),
				link('gone', { revokedAt: '2026-12-02T00:00:00Z', active: false }),
				link('capped', { maxTotalBytes: 1024 * 1024, files: 1, bytes: 512 * 1024 }),
			],
			nextCursor: null,
		} })
		const wrapper = await mountSuspended(UploadRequestsPage)

		const rows = wrapper.findAll('[data-testid="upload-requests"] tbody tr')
		expect(rows[0]!.text()).toContain('1 arriving')
		expect(rows[0]!.find('button[aria-label="Revoke upload link for busy"]').exists()).toBe(true)
		expect(rows[0]!.find('button[aria-label="Copy upload link for busy"]').exists()).toBe(false)
		expect(rows[1]!.find('button[aria-label^="Revoke"]').exists()).toBe(false)
		expect(rows[2]!.text()).toContain('512.0 KiB of 1.0 MiB')
		wrapper.unmount()
	})
})
