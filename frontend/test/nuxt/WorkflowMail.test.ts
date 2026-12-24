import type { PropType } from 'vue'
import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { AutomationsMailEmails, AutomationsMailStatus, AutomationsWorkflowMail } from '#components'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getMail = Api.getWorkflowMail as unknown as Fn
const discardMail = Api.discardWorkflowMail as unknown as Fn
const continueMail = Api.continueWorkflowMail as unknown as Fn

const status = (overrides: Partial<Api.MailStatus> = {}): Api.MailStatus => ({ waiting: 0, failed: 0, problem: null, connectionId: 'c1', lastCheckedAt: null, nextCheckAt: null, lastMatchAt: null, checking: false, ...overrides })
const workflow = (overrides: Partial<WorkflowItem> = {}) => ({ id: 'w1', enabled: true, publishedRevision: 1, triggerType: 'avenvail.core.email-received@1', ...overrides }) as WorkflowItem

const checkMail = Api.checkWorkflowMail as unknown as Fn
const listMail = Api.listWorkflowMail as unknown as Fn
const retryMail = Api.retryWorkflowMail as unknown as Fn

/** The parts of the workflow page that share one mail state. */
const Host = defineComponent({
	props: { workflow: { type: Object as PropType<WorkflowItem>, required: true } },
	setup(props) {
		const state = useWorkflowMail(() => props.workflow)
		return () => h('div', [
			h(AutomationsWorkflowMail, { workflow: props.workflow, state }),
			h(AutomationsMailStatus, { active: props.workflow.enabled, state }),
			h(AutomationsMailEmails, { state, held: !props.workflow.enabled }),
		])
	},
})

const mounted: { unmount: () => void }[] = []

async function mountMail(mail: Api.MailStatus, item = workflow()) {
	getMail.mockResolvedValue({ data: mail })
	const wrapper = await mountSuspended(Host, { props: { workflow: item } })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

beforeEach(() => {
	for (const fn of [getMail, discardMail, continueMail, checkMail, listMail, retryMail]) fn.mockReset()
})
afterEach(() => mounted.splice(0).forEach(w => w.unmount()))

describe('mail waiting for a workflow', () => {
	it('asks only for workflows that start from email', async () => {
		await mountMail(status(), workflow({ triggerType: 'avenvail.core.webhook@1' }))
		expect(getMail).not.toHaveBeenCalled()
	})

	it('shows nothing while mail comes in normally', async () => {
		const wrapper = await mountMail(status({ waiting: 2 }))
		expect(getMail).toHaveBeenCalledOnce()
		expect(wrapper.find('[data-testid="workflow-mail"]').exists()).toBe(false)
	})

	it('continues from now after the server renumbered the folder', async () => {
		const wrapper = await mountMail(status({ problem: 'mailbox_reset' }))
		continueMail.mockResolvedValue({ data: status() })
		await wrapper.find('[data-testid="mail-continue"]').trigger('click')
		await flushPromises()
		expect(continueMail).toHaveBeenCalledWith({ path: { id: 'w1' } })
		expect(wrapper.find('[data-testid="workflow-mail"]').exists()).toBe(false)
	})

	it('links to the connection when the mailbox refuses the sign-in', async () => {
		const wrapper = await mountMail(status({ problem: 'sign_in_paused' }))
		expect(wrapper.find('[data-testid="mail-connection"]').attributes('href')).toBe('/automations/connections/c1')
	})

	it('says why the last check failed', async () => {
		const wrapper = await mountMail(status({ problem: 'connection_timeout' }))
		expect(wrapper.find('[data-testid="mail-problem"]').text()).toContain('The service didn\'t answer in time. Avenvail tries again every few minutes.')
	})

	it('offers to discard mail held while the workflow is off', async () => {
		const wrapper = await mountMail(status({ waiting: 1 }), workflow({ enabled: false }))
		expect(wrapper.find('[data-testid="mail-held"]').text()).toContain('1 email is waiting')
		discardMail.mockResolvedValue({ data: status() })
		await wrapper.find('[data-testid="mail-discard-held"]').trigger('click')
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="mail-discard-confirm"]')).not.toBeNull())
		expect(discardMail).not.toHaveBeenCalled()
		document.body.querySelector<HTMLElement>('[data-testid="mail-discard-confirm"]')!.click()
		await flushPromises()
		expect(discardMail).toHaveBeenCalledWith({ path: { id: 'w1' }, query: { failed: false } })
		expect(wrapper.find('[data-testid="workflow-mail"]').exists()).toBe(false)
	})

	it('closes the discard dialog when another workflow is shown', async () => {
		const wrapper = await mountMail(status({ failed: 1 }))
		await wrapper.find('[data-testid="mail-discard-failed"]').trigger('click')
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="mail-discard-confirm"]')).not.toBeNull())
		await wrapper.setProps({ workflow: workflow({ id: 'w2' }) })
		await flushPromises()
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="mail-discard-confirm"]')).toBeNull())
	})

	it('counts emails that couldn\'t start a run', async () => {
		const wrapper = await mountMail(status({ failed: 3 }))
		expect(wrapper.find('[data-testid="mail-failed"]').text()).toContain('3 emails couldn\'t start a run')
	})

	it('tells a mailbox where nothing matched from a folder it can\'t read', async () => {
		const quiet = await mountMail(status({ lastCheckedAt: new Date().toISOString() }))
		expect(quiet.find('[data-testid="mail-summary"]').text()).toBe('Connected')
		expect(quiet.find('[data-testid="mail-summary-help"]').text()).toBe('No new email has matched since the workflow was turned on.')
		const broken = await mountMail(status({ problem: 'mailbox_folder_missing' }))
		expect(broken.find('[data-testid="mail-summary"]').text()).toBe('Couldn\'t check the mailbox')
		expect(broken.find('[data-testid="mail-summary-help"]').text()).toContain('The folder isn\'t in the mailbox any more.')
	})

	it('checks now and follows the check until it\'s done', async () => {
		vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
		try {
			const wrapper = await mountMail(status({ lastCheckedAt: new Date().toISOString() }))
			checkMail.mockResolvedValue({ data: status({ checking: true }) })
			await wrapper.find('[data-testid="mail-check"]').trigger('click')
			await flushPromises()
			expect(checkMail).toHaveBeenCalledWith({ path: { id: 'w1' } })
			expect(wrapper.find('[data-testid="mail-summary"]').text()).toBe('Checking for new email')
			expect(wrapper.find('[data-testid="mail-check"]').attributes('disabled')).toBeDefined()

			getMail.mockResolvedValue({ data: status({ lastCheckedAt: new Date().toISOString(), lastMatchAt: new Date().toISOString() }) })
			vi.advanceTimersByTime(2000)
			await flushPromises()
			expect(wrapper.find('[data-testid="mail-summary-help"]').text()).toContain('Last matching email found')
		}
		finally {
			vi.useRealTimers()
		}
	})

	it('can\'t check while the sign-in is paused or the folder needs a decision', async () => {
		for (const problem of ['sign_in_paused', 'mailbox_reset']) {
			const wrapper = await mountMail(status({ problem }))
			expect(wrapper.find('[data-testid="mail-check"]').attributes('disabled')).toBeDefined()
		}
	})

	it('lists failed emails to retry or skip', async () => {
		const wrapper = await mountMail(status({ failed: 2 }))
		const email = (id: string): Api.PendingEmailItem => ({ id, state: 'failed', receivedAt: '2026-11-03T09:30:00Z', size: 2048, attempts: 1, nextAttemptAt: null, errorCode: 'message_missing', errorMessage: 'Gone.' })
		listMail.mockResolvedValue({ data: { items: [email('e1'), email('e2')] } })
		await wrapper.find('[data-testid="mail-show-failed"]').trigger('click')
		await vi.waitFor(() => expect(document.body.querySelectorAll('[data-testid="mail-item"]')).toHaveLength(2))
		expect(document.body.querySelector('[data-testid="mail-item"]')!.textContent).toContain('The email isn\'t in the folder any more.')

		retryMail.mockResolvedValue({ data: status({ waiting: 1, failed: 1 }) })
		listMail.mockResolvedValue({ data: { items: [email('e2')] } })
		document.body.querySelector<HTMLElement>('[data-testid="mail-retry"]')!.click()
		await flushPromises()
		expect(retryMail).toHaveBeenCalledWith({ path: { id: 'w1' }, query: { email: 'e1' } })
		expect(listMail).toHaveBeenCalledTimes(2)
		await vi.waitFor(() => expect(document.body.querySelectorAll('[data-testid="mail-item"]')).toHaveLength(1))

		discardMail.mockResolvedValue({ data: status() })
		document.body.querySelector<HTMLElement>('[data-testid="mail-skip"]')!.click()
		await flushPromises()
		expect(discardMail).toHaveBeenCalledWith({ path: { id: 'w1' }, query: { email: 'e2' } })
	})

	it('looks often until the first check after turning on, then every 30 seconds', async () => {
		vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
		try {
			await mountMail(status({ connectionId: null }))
			vi.advanceTimersByTime(2000)
			await flushPromises()
			expect(getMail).toHaveBeenCalledTimes(2)

			getMail.mockResolvedValue({ data: status({ lastCheckedAt: new Date().toISOString() }) })
			vi.advanceTimersByTime(2000)
			await flushPromises()
			vi.advanceTimersByTime(20_000)
			await flushPromises()
			expect(getMail).toHaveBeenCalledTimes(3)
		}
		finally {
			vi.useRealTimers()
		}
	})
})
