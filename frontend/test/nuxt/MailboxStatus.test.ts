import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AutomationsMailTimes, AutomationsTriggerPanel, ConnectionsMailboxStatus } from '#components'
import * as Api from '~/api/generated'

const getMailbox = Api.getConnectionMailbox as unknown as ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>

const reader = (overrides: Partial<Api.MailWorkflowItem> = {}): Api.MailWorkflowItem => ({
	workflowId: 'w1', name: 'Bills', enabled: true, folder: 'Bills', waiting: 0, failed: 0, problem: null, lastMatchAt: null, ...overrides,
})

let wrapper: { unmount: () => void } | undefined

async function mount(workflows: Api.MailWorkflowItem[]) {
	getMailbox.mockResolvedValue({ data: { problem: null, checking: false, lastCheckedAt: new Date().toISOString(), nextCheckAt: null, workflows } })
	const mounted = await mountSuspended(ConnectionsMailboxStatus, { props: { connectionId: 'c1' } })
	wrapper = mounted
	await flushPromises()
	return mounted
}

beforeEach(() => { getMailbox.mockReset() })
afterEach(() => wrapper?.unmount())

describe('a mailbox on its connection\'s page', () => {
	it('offers no check and isn\'t called connected when every workflow is stopped', async () => {
		const stopped = await mount([reader({ problem: 'mailbox_reset' })])
		expect(stopped.find('[data-testid="mailbox-summary"]').text()).toBe('Stopped reading email')
		expect(stopped.find('[data-testid="mailbox-check"]').exists()).toBe(false)
	})

	it('stays connected while another workflow still reads it', async () => {
		const mixed = await mount([reader({ problem: 'mailbox_reset' }), reader({ workflowId: 'w2' })])
		expect(mixed.find('[data-testid="mailbox-summary"]').text()).toBe('Connected')
		expect(mixed.find('[data-testid="mailbox-check"]').exists()).toBe(true)
	})
})

it('keeps check times current without new data', async () => {
	vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] })
	try {
		const times = await mountSuspended(AutomationsMailTimes, {
			props: { last: new Date().toISOString(), next: new Date(Date.now() + 300_000).toISOString() },
		})
		wrapper = times
		const next = () => times.find('[data-testid="mail-next-check"]').text()
		expect(next()).toBe('in 5 minutes')
		vi.advanceTimersByTime(180_000)
		await nextTick()
		expect(next()).toBe('in 2 minutes')
		expect(times.find('[data-testid="mail-last-check"]').text()).toBe('3 minutes ago')
		vi.advanceTimersByTime(120_000)
		await nextTick()
		expect(next()).toBe('Soon')
	}
	finally {
		vi.useRealTimers()
	}
})

it('asks to publish when an active workflow only starts from email in the draft', async () => {
	const state = { mail: ref(null), busy: ref(false), listOpen: ref(false), check: () => {} } as unknown as WorkflowMailState
	const panel = await mountSuspended(AutomationsTriggerPanel, {
		props: {
			nodeId: 'avenvail.core.email-received', override: null, workflowZone: 'UTC', publishedZone: 'UTC', mail: state,
			workflow: { id: 'w1', enabled: true, publishedRevision: 1, draftChanged: true, triggerType: 'avenvail.core.webhook@1' } as WorkflowItem,
		},
	})
	wrapper = panel
	expect(panel.find('[data-testid="mail-off"]').text()).toContain('Publish your changes')
	expect(panel.find('[data-testid="mail-check"]').exists()).toBe(false)
})
