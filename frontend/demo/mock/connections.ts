import type { HttpHandler } from 'msw'
import type * as Api from '~/api/generated'
import type { DemoStore } from './store'
import * as H from '~/api/generated/msw.gen'
import { notFound, on, Problem } from './http'

// Connections can be created and edited, but the demo never contacts the service: tests answer "not verified",
// and secrets are dropped as soon as they arrive.

const sampleModels = ['qwen3-vl:8b', 'llama3.2-vision:11b', 'gemma3:12b', 'mistral-small3.2:24b']

function findConnection(store: DemoStore, id: string) {
	const connection = store.state.connections.find(c => c.id === id)
	if (!connection) throw notFound('connection')
	return connection
}

function secretKeys(store: DemoStore, typeId: string) {
	const type = store.catalog.connectionTypes.items.find(t => t.id === typeId)
	const properties = (type?.settings as { properties?: Record<string, { 'x-secret'?: boolean }> } | undefined)?.properties ?? {}
	return new Set(Object.entries(properties).filter(([, p]) => p['x-secret']).map(([k]) => k))
}

/** Keeps the settings a visitor typed, but replaces every secret with "set" so none is stored. */
function cleanSettings(store: DemoStore, typeId: string, settings: Record<string, unknown>, previous: Record<string, unknown> = {}) {
	const secrets = secretKeys(store, typeId)
	const clean: Record<string, unknown> = {}
	for (const [key, value] of Object.entries(settings)) {
		if (secrets.has(key)) clean[key] = { set: (typeof value === 'string' && value.length > 0) || !!(previous[key] as { set?: boolean } | undefined)?.set }
		else clean[key] = value
	}
	return clean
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
		on(H.handleCreateConnection, async ({ request }) => {
			const body = await request.json()
			const type = store.catalog.connectionTypes.items.find(t => t.id === body.typeId)
			if (!type) throw new Problem(400, 'connection_type_unknown', 'Choose a kind of connection.')
			const preset = type.presets.find(p => p.id === body.presetId) ?? null
			const now = store.now()
			const connection: Api.ConnectionItem = {
				id: store.id(),
				typeId: type.id,
				presetId: preset?.id ?? null,
				hosting: preset?.hosting ?? null,
				installed: true,
				name: body.name?.trim() || preset?.name || type.name,
				settings: cleanSettings(store, type.id, { ...preset?.settings, ...body.settings }) as Api.JsonObject,
				features: Object.fromEntries(type.provides.map(p => [p.key, p.features])),
				provides: type.provides,
				endpoint: typeof body.settings?.baseUrl === 'string' ? body.settings.baseUrl : typeof body.settings?.url === 'string' ? body.settings.url : null,
				allowPrivateNetwork: body.allowPrivateNetwork ?? false,
				limits: { perMinute: null, perDay: null, concurrent: null, tokensPerDay: null, ...body.limits },
				lastTest: null,
				today: null,
				usedBy: [],
				revision: 1,
				createdAt: now,
				updatedAt: now,
				timeoutSeconds: body.timeoutSeconds ?? null,
			}
			store.state.connections.push(connection)
			store.changed('connections.changed')
			return view(store, connection)
		}, 201),
		on(H.handleUpdateConnection, async ({ params, request }) => {
			const connection = findConnection(store, params.id)
			const body = await request.json()
			if (body.name) connection.name = body.name.trim()
			if (body.settings) connection.settings = cleanSettings(store, connection.typeId, { ...connection.settings, ...body.settings }, connection.settings) as Api.JsonObject
			if (body.limits) connection.limits = { ...connection.limits, ...body.limits }
			if (body.allowPrivateNetwork !== undefined && body.allowPrivateNetwork !== null) connection.allowPrivateNetwork = body.allowPrivateNetwork
			if (body.timeoutSeconds !== undefined && body.timeoutSeconds !== null) connection.timeoutSeconds = body.timeoutSeconds || null
			connection.revision += 1
			connection.updatedAt = store.now()
			store.changed('connections.changed')
			return view(store, connection)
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
		on(H.handleTestDraftConnection, () => unverified(store)),
		on(H.handleGetConnectionUsage, () => ({ items: [] })),
		on(H.handleListInheritingWorkflows, () => ({ items: [] })),
		on(H.handleListConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleRefreshConnectionModels, ({ params }) => catalog(store, findConnection(store, params.id))),
		on(H.handleListDraftConnectionModels, () => ({ ...catalog(store, { settings: {}, features: {}, updatedAt: store.now() } as unknown as Api.ConnectionItem) })),
	]
}
