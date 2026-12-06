import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import { notFound, on, Problem, unavailable } from './http'

// Only the sample connections exist, with placeholder hosts and no secrets. Visitors can use, test (answered "not
// verified") and delete them, but never add or edit one, so nobody is asked for a real address or key.

const sampleModels = ['qwen3-vl:8b', 'llama3.2-vision:11b', 'gemma3:12b', 'mistral-small3.2:24b']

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
		on(H.handleDeleteConnection, ({ params }) => {
			const connection = findConnection(store, params.id)
			if (usedBy(store, connection.id).length) throw new Problem(409, 'connection_in_use', 'Workflows still use this connection.')
			store.state.connections = store.state.connections.filter(c => c.id !== connection.id)
			store.changed('connections.changed')
			return undefined
		}),
		on(H.handleTestConnection, ({ params }) => {
			const connection = findConnection(store, params.id)
			connection.lastTest = unverified(store)
			return view(store, connection)
		}),
		on(H.handleTestDraftConnection, () => {
			throw unavailable()
		}),
		on(H.handleGetConnectionUsage, () => ({ items: [] })),
		on(H.handleListInheritingWorkflows, () => ({ items: [] })),
		on(H.handleListConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleRefreshConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleListDraftConnectionModels, () => {
			throw unavailable()
		}),
	]
}
