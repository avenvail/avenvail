import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import type { vi } from 'vitest'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { AutomationsMailPreview } from '#components'
import * as Api from '~/api/generated'

const preview = Api.previewWorkflowMail as unknown as ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>

const email = (overrides: Partial<Api.PreviewedEmailItem> = {}): Api.PreviewedEmailItem => ({
	id: '7.1..k', receivedAt: '2026-11-03T09:30:00Z', from: 'billing@example.com', fromName: 'Example Billing', subject: 'Your bill',
	attachments: 1, size: 1000, matches: true, passed: ['from'], missed: [], problem: null, ...overrides,
})

let wrapper: Awaited<ReturnType<typeof open>> | undefined
const open = () => mountSuspended(AutomationsMailPreview, { props: { open: true, workflowId: 'w1' }, attachTo: document.body })
const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`)

async function show(items: Api.PreviewedEmailItem[]) {
	preview.mockResolvedValue({ data: { items } })
	wrapper = await open()
	await flushPromises()
}

beforeEach(() => { preview.mockReset() })
afterEach(() => {
	wrapper?.unmount()
	document.body.innerHTML = ''
})

describe('previewing emails', () => {
	it('says why each email does or doesn\'t match, and offers to test with it', async () => {
		const other = email({ id: '7.2..k', matches: false, missed: ['subject', 'attachments'], attachments: 0 })
		await show([email(), other, email({ matches: null, passed: [], attachments: null }), email({ matches: true, passed: [] }), email({ matches: false, passed: [], problem: 'unreadable' })])

		expect(find('preview-summary')!.textContent).toContain('2 of the 5 most recent emails match.')
		const rows = [...document.body.querySelectorAll('[data-testid="preview-email"]')]
		const reasons = rows.map(r => [...r.querySelectorAll('[data-testid="preview-reason"]')].map(e => e.textContent!.trim()))
		expect(reasons).toEqual([
			['Matches: From'],
			['Doesn\'t match: Subject, Attachments', 'Matches: From'],
			['The mail server doesn\'t say which files it has. Avenvail checks when it downloads the email.'],
			['No filters are set'],
			['The mail server can\'t give this email in a readable form'],
		])
		expect(rows.map(r => !!r.querySelector('[data-testid="preview-test"]'))).toEqual([true, true, true, true, false])
		rows[1]!.querySelector<HTMLElement>('[data-testid="preview-test"]')!.click()
		expect(wrapper!.emitted('test')).toEqual([[other]])
	})

	it('tells nothing matched, an empty folder and an unreadable one apart', async () => {
		await show([email({ matches: false, passed: [], missed: ['from'] })])
		expect(find('preview-none')!.textContent).toContain('Connected, but nothing matches')
		expect(find('preview-email')).not.toBeNull()

		preview.mockResolvedValue({ data: { items: [] } })
		find('preview-reload')!.click()
		await flushPromises()
		expect(find('preview-empty')).not.toBeNull()

		preview.mockRejectedValue({ data: { code: 'mailbox_folder_missing' } })
		find('preview-reload')!.click()
		await flushPromises()
		expect(find('preview-error')!.textContent).toContain('Couldn\'t read this folder')
		expect(find('preview-error')!.textContent).toContain('The folder isn\'t in the mailbox any more.')
	})
})
