import { expect, test } from './base'
import { confirmIdentity } from './helpers'

const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
const headers = { 'X-Avenvail-Request': '1', 'Origin': origin }

test('the schedule inherits the workflow zone and a legacy edit keeps its UTC schedule through publish', async ({ page: admin, browser }) => {
	// Give this account a zone without changing the shared admin's preferences.
	await confirmIdentity(admin)
	const created = await admin.request.post('/api/v1/users', { headers, data: { userName: `e2e-${Date.now().toString(36)}-zones` } })
	expect(created.status()).toBe(201)
	const { setupUrl, user } = await created.json()
	const context = await browser.newContext({ storageState: { cookies: [], origins: [] }, timezoneId: 'Pacific/Pago_Pago' })
	try {
		const page = await context.newPage()
		await page.goto(new URL(setupUrl).pathname + new URL(setupUrl).hash)
		await page.getByLabel('New password', { exact: true }).fill('e2e zones member passphrase')
		await page.getByLabel('Confirm new password').fill('e2e zones member passphrase')
		await page.getByRole('button', { name: 'Set password and sign in' }).click()
		await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
		expect((await page.request.put('/api/v1/account/time-zone', { headers, data: { timeZone: 'America/Chicago' } })).ok()).toBe(true)

		const definition = {
			schemaVersion: 2,
			kind: 'library',
			options: { timeZone: 'Pacific/Kiritimati' },
			trigger: { type: 'avenvail.core.schedule@1', settings: { at: '09:00' } },
			steps: [{ id: 'wait', type: 'avenvail.core.wait@1', settings: { duration: 'PT5S' } }],
			edges: [{ from: 'trigger', to: 'wait' }],
		}
		const response = await page.request.post('/api/v1/workflows', { headers, data: { name: 'Daily', definition } })
		expect(response.status()).toBe(201)
		const { id } = await response.json()
		const path = `/api/v1/workflows/${id}`
		expect((await page.request.post(`${path}/publish`, { headers })).ok()).toBe(true)
		const enabled = await page.request.post(`${path}/enable`, { headers })
		expect((await enabled.json()).nextRunAt).toContain('T19:00:00')
		// The browser, server, account and workflow are all in different zones here. The list follows the account.
		await page.goto('/automations')
		const next = page.getByTestId('workflow-next-run')
		const at = new Date((await enabled.json()).nextRunAt)
		await expect(next).toContainText(at.toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'short', timeZone: 'America/Chicago' }))
		await expect(next).toHaveAttribute('title', /America\/Chicago \(UTC\u22120[56]:00\)/)
		await page.goto(`/automations/${id}`)
		await page.getByTestId('node-trigger').click()
		await expect(page.getByTestId('schedule-zone')).toContainText('Workflow default · Pacific/Kiritimati (UTC+14:00)')
		await expect(page.getByTestId('schedule-next')).toContainText(/9:00\s*AM GMT\+14/)
		await expect(page.getByTestId('date-rules-note')).toHaveCount(0)
		const zone = page.getByTestId('setting-/timeZone').getByRole('button', { name: 'Time zone', exact: true })
		await zone.click()
		await page.getByPlaceholder('Search by city, region or UTC offset').fill('Kathmandu')
		await page.getByRole('option', { name: /Asia\/Kathmandu/ }).click()
		await expect(zone).toContainText('Asia/Kathmandu')
		// Until publish, the preview continues to describe the active revision.
		await expect(page.getByTestId('schedule-next')).toContainText(/9:00\s*AM GMT\+14/)
		await zone.click()
		await page.getByPlaceholder('Search by city, region or UTC offset').fill('Workflow time zone')
		await page.getByRole('option', { name: 'Workflow time zone (Pacific/Kiritimati)' }).click()
		await expect(page.getByTestId('schedule-zone')).toBeVisible()
		await expect(page.getByTestId('save-state')).toHaveText('Draft saved')

		// New API submissions always upgrade, so supply the pre-upgrade revision on this read only.
		await page.route(url => url.pathname === path, async (route) => {
			const detail = await route.fetch()
			const legacy = { ...definition, schemaVersion: 1 }
			await route.fulfill({ response: detail, json: { ...await detail.json(), published: legacy, draft: legacy } })
		}, { times: 1 })
		await page.reload()
		const note = page.getByTestId('date-rules-note')
		await expect(note.getByRole('link')).toHaveAttribute('href', /\/automations\/editor#date-rules$/)
		await page.getByTestId('node-trigger').click()
		const time = page.getByTestId('setting-/at').locator('input')
		await time.fill('10:00')
		await expect(note).toContainText('This draft uses the new date rules')
		const save = page.waitForRequest(r => r.method() === 'PUT' && r.url().endsWith(`${path}/draft`))
		await time.fill('11:00')
		await page.getByTestId('workflow-publish').click()
		expect((await save).postDataJSON().definition).toMatchObject({ schemaVersion: 2, trigger: { settings: { at: '11:00', timeZone: 'UTC' } } })
		await expect(page.getByRole('dialog')).toContainText('calendar dates by day')
		await page.getByTestId('publish-dates-confirm').click()
		await expect(note).toHaveCount(0)
		const result = await (await page.request.get(path)).json()
		expect(result.workflow.nextRunAt).toContain('T11:00:00')
		expect(result.scheduleTimeZone).toEqual({ id: 'UTC', source: 'schedule' })

		// On the browser's clock this is an ordinary time. It falls in a gap on the account's clock.
		const wait = await page.request.post('/api/v1/workflows', {
			headers,
			data: {
				name: 'Local wait',
				definition: { ...definition, steps: [{ id: 'wait', type: 'avenvail.core.wait@1', settings: { until: '2027-03-14T02:30' } }] },
			},
		})
		expect(wait.status()).toBe(201)
		await page.goto(`/automations/${(await wait.json()).id}?tab=settings`)
		await page.getByTestId('option-timeZone').getByRole('button', { name: 'Time zone', exact: true }).click()
		await page.getByPlaceholder('Search by city, region or UTC offset').fill('Account default')
		await page.getByRole('option', { name: 'Account default (America/Chicago)' }).click()
		await expect(page.getByTestId('workflow-zone')).toContainText('Account default · America/Chicago')
		await page.getByRole('tab', { name: 'Editor' }).click()
		await page.getByTestId('node-wait').click()
		await expect(page.getByTestId('date-zone')).toContainText('America/Chicago')
		const gap = '2027-03-14 02:30 does not exist in America/Chicago'
		await expect(page.getByTestId('setting-/until')).toContainText(gap)
		await page.getByTestId('workflow-test').click()
		await expect(page.getByTestId('problem-list')).toContainText(gap)
		await expect(page.getByRole('dialog')).toHaveCount(0)
		await page.getByTestId('problems-toggle').click()
		await page.getByTestId('workflow-publish').click()
		await expect(page.getByTestId('problem-list')).toContainText(gap)
	}
	finally {
		await context.close()
		expect((await admin.request.delete(`/api/v1/users/${user.id}`, { headers })).ok()).toBe(true)
	}
})
