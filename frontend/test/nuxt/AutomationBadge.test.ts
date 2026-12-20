import { mountSuspended } from '@nuxt/test-utils/runtime'
import { describe, expect, it } from 'vitest'
import { FilesAutomationBadge } from '#components'

function status(over: Partial<FileAutomationStatus>): FileAutomationStatus {
	return { state: 'running', running: 0, runId: null, processing: null, startsWhenProcessed: false, ...over }
}

async function label(s: FileAutomationStatus) {
	const wrapper = await mountSuspended(FilesAutomationBadge, { props: { status: s } })
	const badge = wrapper.find('[data-testid="file-automation"]')
	const result = { label: badge.attributes('aria-label'), state: badge.attributes('data-state'), spins: badge.find('.animate-spin').exists() }
	wrapper.unmount()
	return result
}

describe('FilesAutomationBadge', () => {
	it('spins and names the processors while file processing is at work', async () => {
		const shown = await label(status({ state: 'processing', processing: ['Transcript', 'Video thumbnails'] }))
		expect(shown).toEqual({ label: 'Processing: Transcript, Video thumbnails.', state: 'processing', spins: true })
	})

	it('says a workflow waits for processing when one starts after it', async () => {
		const shown = await label(status({ state: 'processing', processing: ['Transcript'], startsWhenProcessed: true }))
		expect(shown.label).toBe('Processing: Transcript. Workflows that wait for file processing start when it\'s done.')
	})

	it('names processing next to running workflows and failed runs', async () => {
		expect((await label(status({ state: 'running', running: 2, processing: ['Transcript'] }))).label).toBe('Running 2 automations. Processing: Transcript.')
		expect((await label(status({ state: 'failed' }))).label).toBe('An automation failed.')
	})
})

describe('isBusy', () => {
	it('counts running workflows and processing at work, not finished runs', () => {
		expect(isBusy(status({ state: 'running', running: 1 }))).toBe(true)
		expect(isBusy(status({ state: 'attention', processing: ['Transcript'] }))).toBe(true)
		expect(isBusy(status({ state: 'failed' }))).toBe(false)
		expect(isBusy(null)).toBe(false)
	})

	it('changes the status key when processing finishes', () => {
		expect(automationKey(status({ state: 'processing', processing: ['Transcript'] }))).not.toBe(automationKey(status({ state: 'processing', processing: null })))
	})

	it('keeps only what workflow runs decide in the workflow key', () => {
		expect(workflowKey(status({ state: 'processing', processing: ['Transcript'] }))).toBe('')
		expect(workflowKey(status({ state: 'processing', runId: 'r1', processing: ['Transcript'] }))).toBe(workflowKey(status({ state: 'failed', runId: 'r1' })))
		expect(workflowKey(status({ state: 'running', running: 1, processing: ['Transcript'], startsWhenProcessed: true }))).toBe(workflowKey(status({ state: 'running', running: 1 })))
	})
})
