import { test as setup } from './base'
import { signIn } from './helpers'

setup('sign in', async ({ page }) => {
	await signIn(page)
	await page.context().storageState({ path: '.auth/admin.json' })
})
