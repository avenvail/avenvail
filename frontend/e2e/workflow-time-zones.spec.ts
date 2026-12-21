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
		await page.goto(`/automations/${id}`)
		await page.getByTestId('node-trigger').click()
		await expect(page.getByTestId('schedule-next')).toContainText('Next run')
		await expect(page.getByTestId('date-rules-note')).toHaveCount(0)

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
	}
	finally {
		await context.close()
		expect((await admin.request.delete(`/api/v1/users/${user.id}`, { headers })).ok()).toBe(true)
	}
})
