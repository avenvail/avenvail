import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import AboutPage from '~/pages/settings/about.vue'
import LoginPage from '~/pages/login.vue'
import * as Api from '~/api/generated'
import { withSetup } from './helpers'

type Mock = ReturnType<typeof vi.fn<(options?: unknown) => Promise<unknown>>>
const getSourceCode = vi.mocked(Api.getSourceCode) as unknown as Mock
const getInstance = vi.mocked(Api.getInstance) as unknown as Mock
const getSignInOptions = vi.mocked(Api.getSignInOptions) as unknown as Mock

const source = { license: 'AGPL-3.0-or-later', url: 'https://git.example.com/fork/tree/f00dfeed' }

afterEach(() => {
	document.body.innerHTML = ''
	clearNuxtData()
	vi.mocked(Api.getSourceCode).mockReset()
	vi.mocked(Api.getInstance).mockReset()
	vi.mocked(Api.getSignInOptions).mockReset()
})

describe('source code links', () => {
	it('shows the version, license and this server\'s source link in About', async () => {
		getSourceCode.mockResolvedValue({ data: source })
		getInstance.mockResolvedValue({ data: { version: '1.2.3' } })
		const wrapper = await mountSuspended(AboutPage)
		await vi.waitFor(() => expect(wrapper.find('[data-testid="about-source"]').exists()).toBe(true))
		expect(wrapper.find('[data-testid="about-source"]').attributes('href')).toBe(source.url)
		expect(wrapper.text()).toContain('1.2.3')
		expect(wrapper.text()).toContain('GNU AGPL v3.0 or later')
	})

	it('links to the source from the sign-in page', async () => {
		getSourceCode.mockResolvedValue({ data: source })
		getSignInOptions.mockResolvedValue({ data: { passwordLogin: true, sso: null } })
		const wrapper = await mountSuspended(LoginPage)
		await vi.waitFor(() => expect(wrapper.find('[data-testid="source-code"]').exists()).toBe(true))
		expect(wrapper.find('[data-testid="source-code"]').attributes('href')).toBe(source.url)
	})

	it('lists About in settings for every user', async () => {
		useState('me', () => ({ role: 'member' }))
		const { result: groups, unmount } = await withSetup(() => useSettingsNav())
		expect(groups.value.flatMap(g => g.items.map(i => i.to))).toContain('/settings/about')
		unmount()
	})
})
