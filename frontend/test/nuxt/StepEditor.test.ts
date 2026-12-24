import { mountSuspended } from '@nuxt/test-utils/runtime'
import { flushPromises } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { reactive } from 'vue'
import { AutomationsStepEditor } from '#components'
import * as Api from '~/api/generated'

const dialog = () => document.body.querySelector<HTMLElement>('[data-testid="step-configure-dialog"]')

/** Gives dialogs a closing animation that never ends, as in a browser before its 200 ms have passed. */
function animateClosing() {
	const real = window.getComputedStyle.bind(window)
	vi.spyOn(window, 'getComputedStyle').mockImplementation((el, pseudo) => {
		const style = real(el, pseudo)
		const state = (el as HTMLElement).dataset?.state
		return new Proxy(style, { get: (target, key) => key === 'animationName' ? (state === 'closed' ? 'fade-out' : 'none') : Reflect.get(target, key) })
	})
}

describe('AutomationsStepEditor', () => {
	afterEach(() => {
		vi.restoreAllMocks()
		vi.mocked(Api.createFolder).mockReset()
		vi.mocked(Api.listFolders).mockReset()
		document.body.innerHTML = ''
	})

	it('leaves the destination alone when a folder is created while the editor closes', async () => {
		animateClosing()
		const { promise, resolve } = Promise.withResolvers<unknown>()
		vi.mocked(Api.listFolders).mockResolvedValue({ data: { items: [] } } as never)
		vi.mocked(Api.createFolder).mockReturnValue(promise as never)
		const step = reactive({ id: 'save', type: 'test@1', settings: { originalFolder: true } as Record<string, unknown> })
		const node = { id: 'test', type: 'test@1', pluginId: 'test', name: 'Save', outputs: [], ports: [], settings: { properties: {
			folder: { 'x-type': 'folder', 'x-editor': 'folder', 'x-editor-with': ['originalFolder'], 'title': 'Folder' },
			originalFolder: { 'x-type': 'boolean', 'title': 'Same folder as the original file', 'x-hidden': true },
		} } }
		const wrapper = await mountSuspended(AutomationsStepEditor, {
			props: {
				step, node, 'open': true, 'trigger': false, 'choices': [], 'issues': [], 'suggested': new Set<string>(), 'readonly': false, 'singlePort': true,
				'workflowKind': 'library', 'strict': false, 'outputs': [], 'testHistory': [], 'sourceLabel': (s: string) => s, 'sourceIcon': () => undefined,
				'onUpdate:open': (open: boolean) => wrapper.setProps({ open }),
			} as never,
			attachTo: document.body,
		})
		await vi.waitFor(() => expect(dialog()).not.toBeNull())
		const picker = wrapper.getComponent({ name: 'USelectMenu' })

		picker.vm.$emit('create', 'Slow')
		await vi.waitFor(() => expect(Api.createFolder).toHaveBeenCalled())
		;[...dialog()!.querySelectorAll('button')].find(b => b.textContent?.trim() === 'Done')!.click()
		await flushPromises()
		expect(dialog()).not.toBeNull()

		vi.mocked(Api.listFolders).mockClear()
		resolve({ data: { id: 'f-slow', name: 'Slow', parentId: null } })
		await vi.waitFor(() => expect(Api.listFolders).toHaveBeenCalled())
		await flushPromises()
		expect(step.settings).toEqual({ originalFolder: true })
		wrapper.unmount()
	})
})
