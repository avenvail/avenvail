import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { FilesPasteDialog } from '#components'
import names from '../fixtures/paste-names.json'

const now = new Date(2026, 11, 6, 9, 5, 7)
const language = (value: string) => pasteLanguages.find(l => l.value === value)!

afterEach(() => {
	document.body.innerHTML = ''
})

describe('paste names', () => {
	it('names an untitled paste after the time, with the language extension', () => {
		expect(pasteFileName('', language('text'), now)).toBe('paste-20261206-090507.txt')
		expect(pasteFileName('  ', language('python'), now)).toBe('paste-20261206-090507.py')
	})

	it('gives the name the extension of the chosen language', () => {
		expect(pasteFileName(' notes ', language('markdown'), now)).toBe('notes.md')
		expect(pasteFileName('compose.yml', language('yaml'), now)).toBe('compose.yml')
		expect(pasteFileName('compose.yaml', language('yaml'), now)).toBe('compose.yaml')
		expect(pasteFileName('v1.2 release notes', language('text'), now)).toBe('v1.2 release notes.txt')
		expect(pasteFileName('example.txt', language('python'), now)).toBe('example.py')
		expect(pasteFileName('script.sh', language('text'), now)).toBe('script.txt')
		expect(pasteFileName('notes.v2', language('python'), now)).toBe('notes.v2.py')
		expect(pasteFileName('server.log', language('text'), now)).toBe('server.log')
	})

	it('saves under a name whose extension the share page highlights as the chosen language', () => {
		for (const l of pasteLanguages) {
			for (const typed of ['', 'notes', 'example.txt', 'compose.yml', 'notes.v2', 'example.pyw', 'Dockerfile', 'Dockerfile.dev', 'Dockerfile.py', 'Makefile', '.bashrc', 'app.tsx']) {
				const saved = pasteFileName(typed, l, now)
				expect(pasteLanguageOf(saved)?.value ?? 'text').toBe(l.value)
			}
		}
	})

	it('finds the language a typed name picks', () => {
		expect(pasteLanguageOf('build.PS1')?.value).toBe('powershell')
		expect(pasteLanguageOf('compose.yml')?.value).toBe('yaml')
		expect(pasteLanguageOf('script.unknown')).toBeNull()
		expect(pasteLanguageOf('README')).toBeNull()
	})

	it('picks the same language for a name as share pages do', () => {
		for (const { name, language } of names) expect([name, pasteLanguageOf(name)?.value ?? 'text']).toEqual([name, language])
	})

	it('makes a text file', async () => {
		const file = pasteFile('hi ✓', 'greet', language('bash'), now)
		expect(file.name).toBe('greet.sh')
		expect(file.type).toBe('text/plain')
		expect(file.size).toBe(new TextEncoder().encode('hi ✓').length)
	})

	it('gives every language its own extension', () => {
		const extensions = pasteLanguages.flatMap(l => [l.extension, ...l.aliases ?? []])
		expect(new Set(extensions).size).toBe(extensions.length)
	})
})

describe('FilesPasteDialog', () => {
	async function mount(initialText?: string) {
		const wrapper = await mountSuspended(FilesPasteDialog, { props: { open: true, initialText }, attachTo: document.body })
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="paste-content"]')).not.toBeNull())
		return wrapper
	}

	const input = (testid: string, value: string) => {
		const el = document.body.querySelector<HTMLInputElement | HTMLTextAreaElement>(`[data-testid="${testid}"]`)!
		el.value = value
		el.dispatchEvent(new Event('input'))
	}

	const languageLabel = () => document.body.querySelector('[data-testid="paste-language"]')!.textContent
	const fieldHints = () => document.body.querySelector('[data-testid="paste-form"]')!.textContent

	it('starts with the pasted text, detects its language and saves it as a file named by the language', async () => {
		const wrapper = await mount('def greet(name):\n    return name\n')
		await vi.waitFor(() => expect(document.body.querySelector('[data-testid="paste-content"]')!.textContent).toContain('def greet(name):'))
		expect(languageLabel()).toContain('Python')
		expect(fieldHints()).toContain('Detected')
		input('paste-name', 'hello')
		document.body.querySelector<HTMLFormElement>('[data-testid="paste-form"]')!.requestSubmit()

		await vi.waitFor(() => expect(wrapper.emitted('create')).toBeTruthy())
		const file = wrapper.emitted('create')![0]![0] as File
		expect(file.name).toBe('hello.py')
		expect(await file.text()).toBe('def greet(name):\n    return name\n')
		expect(wrapper.emitted('update:open')?.at(-1)).toEqual([false])
		wrapper.unmount()
	})

	it('lets a typed file name pick the language instead', async () => {
		const wrapper = await mount('print("hi")')
		input('paste-name', 'notes.md')
		await vi.waitFor(() => expect(languageLabel()).toContain('Markdown'))
		expect(fieldHints()).not.toContain('Detected')
		wrapper.unmount()
	})

	it('renames the extension when a different language is chosen', async () => {
		const wrapper = await mount('print("hi")')
		input('paste-name', 'example.txt')
		await vi.waitFor(() => expect(languageLabel()).toContain('Plain text'))
		const select = wrapper.findAllComponents({ name: 'USelectMenu' })[0]!
		select.vm.$emit('update:modelValue', 'python')
		await vi.waitFor(() => expect(document.body.querySelector<HTMLInputElement>('[data-testid="paste-name"]')!.value).toBe('example.py'))
		wrapper.unmount()
	})

	it('detects the language when saved before the detection delay', async () => {
		const wrapper = await mount('Plain words first.')
		const editor = wrapper.findComponent({ name: 'CodeEditor' })
		await vi.waitFor(() => expect(editor.exists()).toBe(true))
		editor.vm.$emit('update:modelValue', 'def greet(name):\n    return name\n')
		document.body.querySelector<HTMLFormElement>('[data-testid="paste-form"]')!.requestSubmit()
		await vi.waitFor(() => expect(wrapper.emitted('create')).toBeTruthy())
		expect((wrapper.emitted('create')![0]![0] as File).name).toMatch(/\.py$/)
		wrapper.unmount()
	})

	it('leaves prose as plain text', async () => {
		const wrapper = await mount('Remember to water the plants.')
		expect(languageLabel()).toContain('Plain text')
		expect(fieldHints()).not.toContain('Detected')
		wrapper.unmount()
	})

	it('does not save an empty paste', async () => {
		const wrapper = await mount()
		expect(document.body.querySelector<HTMLButtonElement>('[data-testid="paste-save"]')!.disabled).toBe(true)
		document.body.querySelector<HTMLFormElement>('[data-testid="paste-form"]')!.requestSubmit()
		await new Promise(r => setTimeout(r, 10))
		expect(wrapper.emitted('create')).toBeUndefined()
		wrapper.unmount()
	})
})
