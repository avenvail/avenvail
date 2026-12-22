import { expect, test } from './base'
import { password, signIn, userName } from './helpers'

const origin = new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin
const headers = { 'Origin': origin, 'X-Avenvail-Request': '1' }

test('a file link opened while signed out opens that file after signing in, once', async ({ page }) => {
	await signIn(page)
	const run = Date.now().toString(36)
	const folder = await (await page.request.post('/api/v1/folders', { data: { name: `e2e-${run}-linked` }, headers })).json() as { id: string }
	const name = `e2e-${run}-linked.txt`
	const upload = await page.request.post(`/api/v1/uploads?folderId=${folder.id}`, {
		headers, multipart: { file: { name, mimeType: 'text/plain', buffer: Buffer.from(`linked ${run}`) } },
	})
	expect(upload.status(), await upload.text()).toBe(201)
	const { id } = await upload.json() as { id: string }

	await page.context().clearCookies()
	await page.goto(`/?file=${id}`)
	await expect(page).toHaveURL('/login')
	await page.getByLabel('User name').fill(userName)
	await page.getByLabel('Password').fill(password)
	await page.getByRole('button', { name: 'Sign in' }).click()

	await expect(page).toHaveURL(`/?file=${id}`)
	await expect(page.getByTestId('file-detail')).toContainText(name)

	await page.goto('/')
	await expect(page.getByRole('button', { name: 'Upload' })).toBeVisible()
	await expect(page).toHaveURL('/')
})
