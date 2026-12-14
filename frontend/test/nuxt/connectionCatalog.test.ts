import { mountSuspended } from '@nuxt/test-utils/runtime'
import { afterEach, describe, expect, it } from 'vitest'
import { ConnectionsServicePicker } from '#components'

function service(key: string, name: string, category: string, group: string | null = null, extra: Partial<ConnectionService> = {}): ConnectionService {
	return {
		key, typeId: key, presetId: null, name, description: `${name} service`, logo: 'i-lucide-plug', category, group, hosting: null, setupUrl: null,
		docsPath: null, keywords: [], settings: {}, advanced: [], primary: [], required: [], capabilities: null, setup: null, ...extra,
	}
}

const services = [
	service('webhook', 'Webhook', 'webhooks', 'custom'),
	service('smtp', 'SMTP server', 'email', 'custom'),
	service('resend', 'Resend', 'email'),
	service('brevo', 'Brevo', 'email'),
	service('custom', 'OpenAI-compatible API', 'ai', 'custom', { keywords: ['ollama'] }),
	service('openrouter', 'OpenRouter', 'ai', 'gateways'),
	service('ollama', 'Ollama', 'ai', 'local', { description: 'Self-hosted language models' }),
	service('openai', 'OpenAI', 'ai', 'hosted'),
	service('anthropic', 'Anthropic', 'ai', 'hosted', { keywords: ['claude'] }),
	service('discord', 'Discord webhook', 'notifications'),
	service('azure', 'Azure OpenAI', 'ai', 'hosted'),
]

const names = (items: ConnectionService[]) => items.map(s => s.name)
const label = (id: string) => id
const groupLabel = (category: string, group: string) => ({ hosted: 'Hosted providers', local: 'Local providers', gateways: 'AI gateways', custom: category === 'ai' ? 'Custom endpoints' : 'Custom integration' })[group] ?? group

describe('connectionCatalog', () => {
	it('lists all services by category in a set order, alphabetically, with custom integrations last', () => {
		const sections = connectionCatalog(services, { category: null, query: '', categoryName: label })
		expect(sections.map(s => s.category)).toEqual(['ai', 'notifications', 'email', 'webhooks'])
		expect(sections[0]!.subsections.map(s => [s.group, names(s.items)])).toEqual([
			[null, ['Anthropic', 'Azure OpenAI', 'Ollama', 'OpenAI', 'OpenRouter']],
			['custom', ['OpenAI-compatible API']],
		])
		expect(sections[2]!.subsections.map(s => names(s.items))).toEqual([['Brevo', 'Resend'], ['SMTP server']])
		expect(sections[3]!.subsections).toEqual([{ id: 'webhooks-custom', group: null, items: [services[0]] }])
	})

	it('lists a selected category under its subheadings, alphabetically, custom endpoints last', () => {
		const [section] = connectionCatalog(services, { category: 'ai', query: '', categoryName: label })
		expect(section!.subsections.map(s => [s.group, names(s.items)])).toEqual([
			['hosted', ['Anthropic', 'Azure OpenAI', 'OpenAI']],
			['local', ['Ollama']],
			['gateways', ['OpenRouter']],
			['custom', ['OpenAI-compatible API']],
		])
	})

	it('ranks search results by relevance, then by name, with custom integrations last', () => {
		const results = (query: string, category: string | null = null) => connectionCatalog(services, { category, query, categoryName: label })[0]?.subsections[0]?.items ?? []
		expect(names(results('openai'))).toEqual(['OpenAI', 'Azure OpenAI', 'OpenAI-compatible API'])
		expect(names(results('ollama'))).toEqual(['Ollama', 'OpenAI-compatible API'])
		expect(names(results('claude'))).toEqual(['Anthropic'])
		expect(names(results('webhook'))).toEqual(['Discord webhook', 'Webhook'])
		expect(names(results('self-hosted'))).toEqual(['Ollama'])
		expect(names(results('open', 'ai'))).toEqual(['OpenAI', 'OpenRouter', 'Azure OpenAI', 'OpenAI-compatible API'])
		expect(results('nothing here')).toEqual([])
	})

	it('finds services by their subheading too', () => {
		const results = (query: string) => names(connectionCatalog(services, { category: null, query, categoryName: label, groupName: groupLabel })[0]?.subsections[0]?.items ?? [])
		expect(results('gateway')).toEqual(['OpenRouter'])
		expect(results('local')).toEqual(['Ollama'])
		expect(results('custom integration')).toEqual(['SMTP server', 'Webhook'])
		expect(connectionCategoryCounts(services, 'hosted', label, groupLabel).get('ai')).toBe(4)
	})

	it('scores name matches above keywords and descriptions, and needs every word', () => {
		const ollama = services.find(s => s.key === 'ollama')!
		expect(serviceRelevance(ollama, ['ollama'])).toBeGreaterThan(serviceRelevance(services.find(s => s.key === 'custom')!, ['ollama']))
		expect(serviceRelevance(ollama, ['ollama', 'nope'])).toBe(0)
		expect(serviceRelevance(ollama, ['language'])).toBeGreaterThan(0)
		expect(serviceRelevance(ollama, ['ai'], 'AI & language models')).toBeGreaterThan(0)
	})

	it('counts services per category, and only matches while searching', () => {
		const counts = connectionCategoryCounts(services, '', label)
		expect(counts.get(null)).toBe(services.length)
		expect(counts.get('ai')).toBe(6)
		const matching = connectionCategoryCounts(services, 'webhook', label)
		expect([...matching]).toEqual([['webhooks', 1], [null, 2], ['notifications', 1]])
	})
})

describe('ConnectionsServicePicker', () => {
	const mounted: { unmount: () => void }[] = []
	afterEach(() => {
		for (const wrapper of mounted.splice(0)) wrapper.unmount()
	})

	async function mount() {
		const wrapper = await mountSuspended(ConnectionsServicePicker, { props: { services } })
		mounted.push(wrapper)
		return wrapper
	}

	const text = (wrapper: Awaited<ReturnType<typeof mount>>, selector: string) => wrapper.findAll(selector).map((e) => {
		const parts = e.findAll('span')
		return parts.length ? parts.map(p => p.text()).join(' ') : e.text()
	})

	it('shows purpose categories with counts, and headings with a custom integration section', async () => {
		const wrapper = await mount()
		expect(text(wrapper, 'nav button')).toEqual(['All services 11', 'AI & language models 6', 'Messaging & notifications 1', 'Email 3', 'Webhooks 1'])
		expect(text(wrapper, '[data-testid="connection-section-ai"] > div:first-child')).toEqual(['AI & language models 6'])
		expect(text(wrapper, '[data-testid^="connection-subsection-"]')).toEqual(['Custom endpoints', 'Custom integration'])
	})

	it('shows how AI services run as subheadings in the AI category', async () => {
		const wrapper = await mount()
		await wrapper.find('[data-testid="connection-category-ai"]').trigger('click')
		expect(text(wrapper, '[data-testid^="connection-subsection-"]')).toEqual(['Hosted providers', 'Local providers', 'AI gateways', 'Custom endpoints'])
		expect(wrapper.findAll('[role="option"]').map(e => e.attributes('data-testid'))).toEqual([
			'connection-service-anthropic', 'connection-service-azure', 'connection-service-openai', 'connection-service-ollama', 'connection-service-openrouter', 'connection-service-custom',
		])
	})

	it('shows a chevron on every row, and keeps rows clear of the sticky headings when scrolled to', async () => {
		const wrapper = await mount()
		expect(wrapper.findAll('[data-testid="connection-service-chevron"]')).toHaveLength(services.length)
		for (const row of wrapper.findAll('[role="option"]')) expect(row.classes()).toContain('scroll-mt-12')
	})

	it('names the transcription category Transcription, and still finds it by speech to text', async () => {
		const transcription = [
			service('worker', 'Avenvail Transcription', 'transcription', null, { keywords: ['speech to text'] }),
			service('server', 'Transcription server', 'transcription', 'custom', { keywords: ['speech to text'] }),
		]
		const wrapper = await mountSuspended(ConnectionsServicePicker, { props: { services: transcription } })
		mounted.push(wrapper)
		expect(text(wrapper, '[data-testid="connection-section-transcription"] > div:first-child')).toEqual(['Transcription 2'])
		await wrapper.find('input[data-testid="connection-service-search"]').setValue('speech to text')
		expect(wrapper.findAll('[role="option"]').map(e => e.attributes('data-testid'))).toEqual(['connection-service-worker', 'connection-service-server'])
	})

	it('finds services by subheading names in the picker', async () => {
		const wrapper = await mount()
		await wrapper.find('input[data-testid="connection-service-search"]').setValue('gateway')
		expect(wrapper.findAll('[role="option"]').map(e => e.attributes('data-testid'))).toEqual(['connection-service-openrouter'])
		expect(text(wrapper, '[data-testid="connection-category-ai"]')).toEqual(['AI & language models 1'])
	})
})
