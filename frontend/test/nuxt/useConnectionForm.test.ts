import { mockNuxtImport } from '@nuxt/test-utils/runtime'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import * as Api from '~/api/generated'
import { deferred, withSetup } from './helpers'

const toast = vi.hoisted(() => ({ notify: vi.fn() }))
mockNuxtImport('useErrorToast', () => () => toast.notify)

function connectionType(id: string, patch: Partial<ConnectionType> = {}): ConnectionType {
	return {
		id,
		name: id,
		description: '',
		icon: 'i-lucide-plug',
		pluginId: 'test',
		pluginRelease: '1',
		timeoutSeconds: 30,
		settingsVersion: 1,
		canSendTest: false,
		provides: [],
		settings: {
			type: 'object',
			properties: {
				url: { type: 'string' },
				token: { 'type': 'string', 'x-secret': true },
				retries: { 'type': 'integer', 'x-advanced': true },
			},
			required: ['url'],
		},
		presets: [],
		category: 'webhooks',
		logo: null,
		setupUrl: null,
		keywords: [],
		listed: true,
		...patch,
	} as unknown as ConnectionType
}

function saved(patch: Partial<ConnectionItem> = {}): ConnectionItem {
	return {
		id: 'c1',
		typeId: 'webhook',
		presetId: null,
		hosting: null,
		installed: true,
		name: 'Webhook',
		settings: { url: 'https://hooks.example.com/a', token: { set: true }, retries: 3 },
		features: {},
		provides: [],
		endpoint: 'https://hooks.example.com',
		allowPrivateNetwork: false,
		limits: { perMinute: null, perDay: 10, concurrent: null, tokensPerDay: null },
		lastTest: null,
		today: null,
		usedBy: [],
		revision: 1,
		createdAt: '2026-01-01T00:00:00Z',
		updatedAt: '2026-01-01T00:00:00Z',
		timeoutSeconds: null,
		...patch,
	} as ConnectionItem
}

const cleanups: (() => void)[] = []

async function setup(connection: ConnectionItem | null = null) {
	const store = await withSetup(() => useConnections())
	store.result.types.value = [connectionType('webhook'), connectionType('other')]
	store.result.connections.value = connection ? [connection] : []
	const { result, unmount } = await withSetup(() => useConnectionForm({ connection: () => connection, isAdmin: () => true }))
	cleanups.push(store.unmount, unmount)
	const service = (typeId: string) => store.result.services.value.find(s => s.typeId === typeId)!
	return { form: result, store: store.result, service }
}

beforeEach(() => {
	toast.notify.mockReset()
	for (const name of ['testDraftConnection', 'testConnection', 'createConnection', 'updateConnection'] as const) vi.mocked(Api[name]).mockReset()
})

afterEach(() => {
	for (const cleanup of cleanups.splice(0)) cleanup()
})

describe('useConnectionForm', () => {
	it('names a new connection after its service, without taking a used name', async () => {
		const { form, store, service } = await setup()
		store.connections.value = [saved()]
		store.connections.value[0]!.name = 'webhook'

		form.pick(service('webhook'))

		expect(form.form.value.name).toBe('webhook 2')
		expect(form.editing.value).toBe(false)
		expect(form.settingsChanged.value).toBe(true)
	})

	it('keeps a draft per service until reset', async () => {
		const { form, service } = await setup()

		form.pick(service('webhook'))
		form.form.value.values.url = 'https://a.example.com'
		form.pick(service('other'))
		expect(form.form.value.values.url).toBeUndefined()
		form.pick(service('webhook'))
		expect(form.form.value.values.url).toBe('https://a.example.com')

		form.reset()
		expect(form.service.value).toBeNull()
		form.pick(service('webhook'))
		expect(form.form.value.values.url).toBeUndefined()
	})

	it('splits settings into primary and advanced fields', async () => {
		const { form, service } = await setup()
		form.pick(service('webhook'))

		expect(form.primary.value.map(f => f.key)).toEqual(['url', 'token'])
		expect(form.advanced.value.map(f => f.key)).toEqual(['retries'])
		expect(form.firstSecret.value).toBe('token')
	})

	it('puts a hosted service\'s required fields first, then its secrets', async () => {
		const { form, store } = await setup()
		const preset = { id: 'mail', name: 'Mail', description: '', icon: 'i-lucide-mail', settings: {}, hosting: 'hosted', docsPath: null, category: 'email', logo: null, setupUrl: null, keywords: [], advanced: [], primary: [], required: [], setup: null, capabilities: [] }
		store.types.value = [connectionType('smtp', {
			settings: {
				type: 'object',
				properties: { host: { type: 'string' }, from: { type: 'string' }, user: { type: 'string' }, password: { 'type': 'string', 'x-secret': true } },
				required: ['host', 'from'],
			},
			presets: [{ ...preset, id: 'key' }, { ...preset, id: 'login', required: ['user', 'password'] }],
		} as unknown as Partial<ConnectionType>)]
		const pick = (id: string) => form.pick(store.services.value.find(s => s.key === `smtp:${id}`)!)

		pick('key')
		expect(form.primary.value.map(f => f.key)).toEqual(['password', 'host', 'from', 'user'])
		pick('login')
		expect(form.primary.value.map(f => f.key)).toEqual(['user', 'password', 'host', 'from'])
	})

	it('loads a saved connection without its secrets and sees no change', async () => {
		const { form } = await setup(saved())
		form.reset()

		expect(form.form.value.values).toEqual({ url: 'https://hooks.example.com/a', retries: 3 })
		expect(form.secretSet('token')).toBe(true)
		expect(form.settingsChanged.value).toBe(false)
		expect(form.host.value).toBe('hooks.example.com')
	})

	it('treats a typed secret, a cleared secret, a new value or a new timeout as a change', async () => {
		const { form } = await setup(saved())
		form.reset()

		form.form.value.values.token = 'new'
		expect(form.settingsChanged.value).toBe(true)
		delete form.form.value.values.token

		form.clearSecret('token')
		expect(form.secretSet('token')).toBe(false)
		expect(form.settingsChanged.value).toBe(true)
		form.keepSecret('token')
		expect(form.settingsChanged.value).toBe(false)

		form.form.value.values.url = 'https://other.example.com/b'
		expect(form.settingsChanged.value).toBe(true)
		expect(form.host.value).toBe('other.example.com')
		form.form.value.values.url = 'https://hooks.example.com/a'

		form.form.value.timeout = 10
		expect(form.settingsChanged.value).toBe(true)
	})

	it('sends a kept secret as blank and a cleared one as null', async () => {
		vi.mocked(Api.updateConnection).mockResolvedValue({ data: saved() } as never)
		const { form } = await setup(saved())
		form.reset()

		await form.save()
		expect(vi.mocked(Api.updateConnection).mock.calls[0]![0].body.settings).toEqual({ url: 'https://hooks.example.com/a', token: '', retries: 3 })

		form.clearSecret('token')
		await form.save()
		expect(vi.mocked(Api.updateConnection).mock.calls[1]![0].body.settings).toEqual({ url: 'https://hooks.example.com/a', token: null, retries: 3 })
	})

	it('creates a connection and adds it to the shared list', async () => {
		const created = saved({ id: 'new', name: 'webhook' })
		vi.mocked(Api.createConnection).mockResolvedValue({ data: created } as never)
		const { form, store, service } = await setup()
		form.pick(service('webhook'))
		form.form.value.values.url = 'https://hooks.example.com/a'
		form.form.value.limits.tokensPerDay = 5

		const item = await form.save()

		expect(item).toEqual(created)
		expect(store.connections.value.map(c => c.id)).toEqual(['new'])
		const body = vi.mocked(Api.createConnection).mock.calls[0]![0].body
		expect(body).toMatchObject({ typeId: 'webhook', presetId: null, name: 'webhook', allowPrivateNetwork: false, timeoutSeconds: null })
		expect(body.limits?.tokensPerDay).toBeNull()
	})

	it('shows validation issues from a failed save and flags advanced ones', async () => {
		const error = Object.assign(new Error('invalid'), { data: { args: { issues: [{ path: '/retries', message: 'Too many' }] } } })
		vi.mocked(Api.createConnection).mockRejectedValue(error)
		const { form, service } = await setup()
		form.pick(service('webhook'))

		expect(await form.save()).toBeNull()

		expect(form.issueFor('retries')).toBe('Too many')
		expect(form.advancedIssue.value).toBe(true)
		expect(toast.notify).toHaveBeenCalledWith(expect.any(String), error)
		expect(form.saving.value).toBe(false)
	})

	it('tests the saved connection until a setting changes', async () => {
		vi.mocked(Api.testConnection).mockResolvedValue({ data: saved({ lastTest: { status: 'passed' } as ConnectionTestItem }) } as never)
		vi.mocked(Api.testDraftConnection).mockResolvedValue({ data: { status: 'failed' } } as never)
		const { form } = await setup(saved())
		form.reset()

		await form.test()
		expect(Api.testConnection).toHaveBeenCalledTimes(1)
		expect(form.form.value.test?.status).toBe('passed')

		form.form.value.values.url = 'https://other.example.com'
		await form.test()
		expect(vi.mocked(Api.testDraftConnection).mock.calls[0]![0].body).toMatchObject({ typeId: 'webhook', connectionId: 'c1', timeoutSeconds: 0 })
		expect(form.form.value.test?.status).toBe('failed')
	})

	it('keeps a late test result on the draft that started it', async () => {
		const response = deferred<{ data: ConnectionTestItem }>()
		vi.mocked(Api.testDraftConnection).mockReturnValue(response.promise as never)
		const { form, service } = await setup()
		form.pick(service('webhook'))

		const testing = form.test()
		form.pick(service('other'))
		response.resolve({ data: { status: 'passed' } as ConnectionTestItem })
		await testing

		expect(form.form.value.test).toBeNull()
		form.pick(service('webhook'))
		expect(form.form.value.test?.status).toBe('passed')
	})
})
