import { flushPromises } from '@vue/test-utils'
import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import WorkflowMail from '~/components/automations/WorkflowMail.vue'
import * as Api from '~/api/generated'

type Fn = ReturnType<typeof vi.fn<(...args: unknown[]) => Promise<unknown>>>
const getMail = Api.getWorkflowMail as unknown as Fn
const discardMail = Api.discardWorkflowMail as unknown as Fn
const continueMail = Api.continueWorkflowMail as unknown as Fn

const status = (overrides: Partial<Api.MailStatus> = {}): Api.MailStatus => ({ waiting: 0, failed: 0, problem: null, connectionId: 'c1', lastCheckedAt: null, ...overrides })
const workflow = (overrides: Partial<WorkflowItem> = {}) => ({ id: 'w1', enabled: true, publishedRevision: 1, triggerType: 'avenvail.core.email-received@1', ...overrides }) as WorkflowItem

const mounted: { unmount: () => void }[] = []

async function mountMail(mail: Api.MailStatus, item = workflow()) {
	getMail.mockResolvedValue({ data: mail })
	const wrapper = await mountSuspended(WorkflowMail, { props: { workflow: item } })
	mounted.push(wrapper)
	await flushPromises()
	return wrapper
}

beforeEach(() => {
	for (const fn of [getMail, discardMail, continueMail]) fn.mockReset()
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
})
