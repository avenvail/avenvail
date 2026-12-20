import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test } from './base'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
/** How the Avenvail server reaches this test's fake services: host.docker.internal when it runs in Docker. */
const fakesHost = process.env.AVENVAIL_E2E_FAKES_HOST ?? 'localhost'

const services = [
	{ domain: 'light', services: { turn_on: { name: 'Turn on', target: { entity: [{ domain: ['light'] }] } } } },
	{ domain: 'notify', services: { persistent_notification: { name: 'Send a persistent notification' } } },
]
const states = [
	{ entity_id: 'light.kitchen', state: 'off', attributes: { friendly_name: 'Kitchen' } },
	{ entity_id: 'switch.fan', state: 'on', attributes: { friendly_name: 'Fan' } },
	{ entity_id: 'camera.front_door', state: 'idle', attributes: { friendly_name: 'Front door' } },
]

/** A Home Assistant that lists its actions and entities. */
async function fakeHomeAssistant() {
	const server: Server = createServer((req, res) => {
		const json = (value: unknown) => {
			res.writeHead(200, { 'Content-Type': 'application/json' })
			res.end(JSON.stringify(value))
		}
		if (req.headers.authorization !== 'Bearer e2e-token') return res.writeHead(401).end()
		if (req.url === '/api/services') return json(services)
		if (req.url === '/api/states') return json(states)
		res.writeHead(404).end()
	})
	await new Promise<void>(resolve => server.listen(0, '0.0.0.0', resolve))
	const url = `http://${fakesHost}:${(server.address() as AddressInfo).port}`
	return { url, close: () => new Promise((resolve) => {
		server.close(resolve)
		server.closeAllConnections()
	}) }
}

test('Run Home Assistant action lists the actions and the entities each action targets', async ({ page }) => {
	const fake = await fakeHomeAssistant()
	try {
		const run = Date.now().toString(36)
		const connection = await page.request.post('/api/v1/connections', { headers, data: { typeId: 'avenvail.homeassistant.server', name: `Home ${run}`, settings: { url: fake.url, token: 'e2e-token' }, allowPrivateNetwork: true } })
		expect(connection.status(), await connection.text()).toBe(201)
		const connectionId = (await connection.json()).id as string
		const steps = [{ id: 'ha', type: 'avenvail.homeassistant.call@1', settings: { connection: { id: connectionId } } }]
		const created = await page.request.post('/api/v1/workflows', { headers, data: { name: `e2e-${run}-home-assistant`, definition: { schemaVersion: 1, kind: 'library', trigger: { type: 'avenvail.core.manual@1' }, steps, edges: [{ from: 'trigger', to: 'ha' }] } } })
		expect(created.status()).toBe(201)
		const id = (await created.json()).id as string

		await page.goto(`/automations/${id}`)
		await page.getByTestId('node-ha').click()
		await page.getByTestId('inspector').getByTestId('step-configure').click()
		const dialog = page.getByTestId('step-configure-dialog')
		await dialog.getByRole('button', { name: /^Action \*?$/ }).click()
		await page.getByRole('option', { name: /light\.turn_on/ }).click()
		await expect(page.getByTestId('save-state')).toHaveText('Draft saved')

		await dialog.getByRole('button', { name: 'Entities', exact: true }).click()
		await expect(page.getByRole('option', { name: /Kitchen/ })).toBeVisible()
		await expect(page.getByRole('option', { name: /Fan/ })).toHaveCount(0)
		await page.getByRole('option', { name: /Kitchen/ }).click()
		await page.keyboard.press('Escape')
		await dialog.getByTestId('configure-done').click()

		await expect.poll(async () => {
			const detail = await (await page.request.get(`/api/v1/workflows/${id}`)).json() as { draft: { steps: { settings: Record<string, unknown> }[] } }
			return detail.draft.steps[0]!.settings
		}).toMatchObject({ action: 'light.turn_on', entities: ['light.kitchen'] })
	}
	finally {
		await fake.close()
	}
})
