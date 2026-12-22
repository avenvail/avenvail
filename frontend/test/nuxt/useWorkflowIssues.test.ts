import { expect, it } from 'vitest'
import { withSetup } from './helpers'

it('blocks fixed Wait times in gaps immediately and merges the server report with the local error', async () => {
	const zone = ref<string | null>('UTC')
	const until = ref<unknown>('2027-03-14T02:30')
	const node = { id: 'avenvail.core.wait', settings: { properties: {} } } as NodeItem
	const serverIssues = ref<ValidationIssue[]>([])
	const { result, unmount } = await withSetup(() => useWorkflowIssues({
		waitZone: () => zone.value,
		steps: () => [{ id: 'wait', node, settings: { until: until.value } }],
		serverIssues,
		applyIssues: (issues) => { serverIssues.value = issues },
	}))
	expect(result.errors.value).toHaveLength(0)
	zone.value = 'America/Chicago'
	expect(result.blocked()).toBe(true)
	expect(result.problemsOpen.value).toBe(true)
	expect(result.errors.value).toMatchObject([{ code: 'wait_time_invalid', stepId: 'wait', path: '/until' }])
	serverIssues.value = [{ ...result.errors.value[0]!, message: 'Server message' }]
	expect(result.errors.value).toHaveLength(1)
	expect(result.errors.value[0]?.message).toContain('2027-03-14 02:30 does not exist in America/Chicago')
	serverIssues.value = []
	zone.value = null
	expect(result.errors.value).toHaveLength(0)
	zone.value = 'America/Chicago'
	until.value = { ref: 'trigger.date' }
	expect(result.errors.value).toHaveLength(0)
	until.value = '2027-03-14T02:30:00Z'
	expect(result.errors.value).toHaveLength(0)
	unmount()
})
