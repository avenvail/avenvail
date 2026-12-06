import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { FilesPasteDialog } from '#components'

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

	it('adds the extension unless the name has one', () => {
		expect(pasteFileName(' notes ', language('markdown'), now)).toBe('notes.md')
		expect(pasteFileName('compose.yml', language('text'), now)).toBe('compose.yml')
		expect(pasteFileName('v1.2 release notes', language('text'), now)).toBe('v1.2 release notes.txt')
	})

	it('finds the language a typed name picks', () => {
		expect(pasteLanguageOf('build.PS1')?.value).toBe('powershell')
		expect(pasteLanguageOf('compose.yml')?.value).toBe('yaml')
		expect(pasteLanguageOf('script.unknown')).toBeNull()
		expect(pasteLanguageOf('README')).toBeNull()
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
