import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import { triggeredByEmail } from '~/utils/workflow'
import { notFound, on, unavailable } from './http'
import { checkTimes, noChecks } from './mailbox'

// Only the sample connections exist, with placeholder hosts and no secrets. Visitors can use, test (answered "not
// verified") and delete them, but never add or edit one, so nobody is asked for a real address or key.

const sampleModels = ['qwen3-vl:8b', 'llama3.2-vision:11b', 'gemma3:12b', 'mistral-small3.2:24b']

const option = (value: string, label: string): Api.ConnectionOption => ({ value, label, description: value, group: value.split('.')[0]! })
const homeAssistantEntities = [
	option('calendar.home', 'Home'),
	option('camera.driveway', 'Driveway'),
	option('camera.front_door', 'Front door'),
	option('input_number.electricity_cost', 'Electricity cost'),
	option('input_number.electricity_used', 'Electricity used'),
	option('light.hallway', 'Hallway'),
	option('todo.household', 'Household'),
	option('todo.shopping_list', 'Shopping list'),
	option('zone.home', 'Home'),
]
const inDomain = (...domains: string[]) => homeAssistantEntities.filter(e => domains.includes(e.group!))
/** What the sample Home Assistant connection offers in step settings. */
const homeAssistantOptions: Record<string, Api.ConnectionOption[]> = {
	'phones': [{ value: 'notify.mobile_app_maya_phone', label: 'maya phone', description: 'notify.mobile_app_maya_phone', group: null }],
	'actions': [option('light.turn_off', 'light.turn_off'), option('light.turn_on', 'light.turn_on'), option('tts.speak', 'tts.speak')],
	'entities': homeAssistantEntities,
	'cameras': inDomain('camera'),
	'calendars': inDomain('calendar'),
	'todo-lists': inDomain('todo'),
	'helpers': inDomain('input_number', 'input_text', 'input_select'),
}

const folder = (value: string, label = value): Api.ConnectionOption => ({ value, label, description: null, group: null })
/** The folders of the sample mailbox. */
const mailboxFolders = [folder('INBOX', 'Inbox'), folder('Receipts'), folder('Travel')]

function optionsOf(connection: Api.ConnectionItem, list: string) {
	if (connection.typeId === 'avenvail.homeassistant.server') return homeAssistantOptions[list] ?? []
	return connection.typeId === 'avenvail.email.imap' && list === 'folders' ? mailboxFolders : []
}

/** The status of the sample mailbox. Nothing ever arrives in it. */
function mailbox(store: DemoStore, id: string): Api.MailboxStatus {
	findConnection(store, id)
	const workflows = store.state.workflows.flatMap(({ workflow, published }) => {
		const settings = workflow.enabled && published && triggeredByEmail(workflow.triggerType)
			? (published as { trigger?: { settings?: { connection?: { id?: string }, folder?: string } } }).trigger?.settings
			: undefined
		return settings?.connection?.id === id
			? [{ workflowId: workflow.id, name: workflow.name, enabled: true, folder: settings.folder ?? '', waiting: 0, failed: 0, problem: null, lastMatchAt: null }]
			: []
	})
	return { problem: null, checking: false, workflows, ...(workflows.length ? checkTimes(store.now()) : noChecks) }
}

function findConnection(store: DemoStore, id: string) {
	const connection = store.state.connections.find(c => c.id === id)
	if (!connection) throw notFound('connection')
	return connection
}

function unverified(store: DemoStore): Api.TestItem {
	return { at: store.now(), status: 'unverified', passed: false, checks: [{ name: 'Demo', status: 'skipped', message: 'The demo never contacts outside services, so this connection wasn\'t tested.' }] as unknown as Api.JsonNode }
}

function usedBy(store: DemoStore, id: string): Api.UsedByItem[] {
	return store.state.workflows.filter(w => JSON.stringify(w.draft ?? w.published).includes(id)).map(w => ({ workflowId: w.workflow.id, name: w.workflow.name }))
}

function view(store: DemoStore, connection: Api.ConnectionItem): Api.ConnectionItem {
	return { ...connection, usedBy: usedBy(store, connection.id) }
}

function catalog(store: DemoStore, connection: Api.ConnectionItem): Api.AiCatalogItem {
	const defaultModel = (connection.settings as { defaultModel?: string }).defaultModel ?? null
	const models = [...new Set([defaultModel, ...sampleModels].filter((m): m is string => !!m))]
	return {
		defaultModel,
		defaultDecisionModel: null,
		defaultExtractionModel: null,
		canList: true,
		fetchedAt: connection.updatedAt,
		error: null,
		errorAt: null,
		stale: false,
		connectionFeatures: connection.features['ai.chat@1'] ?? [],
		models: models.map(id => ({ id, name: null, listed: true, contextTokens: 32768, maxOutputTokens: 8192, kind: 'language', features: { images: { supported: /vl|vision|gemma3/.test(id), source: 'inferred', checkedAt: null } } })),
	}
}

export function connectionHandlers(store: DemoStore): HttpHandler[] {
	return [
		on(H.handleListConnectionTypes, () => store.catalog.connectionTypes),
		on(H.handleListConnections, () => ({ items: store.state.connections.map(c => view(store, c)) })),
		on(H.handleGetConnection, ({ params }) => view(store, findConnection(store, params.id))),
		// Visitors use the sample connections: the demo never asks for a real address or key.
		on(H.handleCreateConnection, () => {
			throw unavailable()
		}, 201),
		on(H.handleUpdateConnection, () => {
			throw unavailable()
		}),
		on(H.handleDeleteConnection, () => {
			throw unavailable()
		}),
		// Before the saved connection's test, whose path also matches /connections/draft/test.
		on(H.handleTestDraftConnection, () => {
			throw unavailable()
		}),
		on(H.handleTestConnection, ({ params }) => {
			const connection = findConnection(store, params.id)
			connection.lastTest = unverified(store)
			return view(store, connection)
		}),
		on(H.handleGetConnectionUsage, () => ({ items: [] })),
		on(H.handleListInheritingWorkflows, () => ({ items: [] })),
		on(H.handleGetConnectionMailbox, ({ params }) => mailbox(store, params.id)),
		on(H.handleCheckConnectionMailbox, ({ params }) => mailbox(store, params.id)),
		on(H.handleListConnectionOptions, ({ params }) => ({
			items: optionsOf(findConnection(store, params.id), params.list),
		})),
		on(H.handleListConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleRefreshConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleListDraftConnectionModels, () => {
			throw unavailable()
		}),
	]
}
