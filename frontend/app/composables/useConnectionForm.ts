import * as Api from '~/api/generated'

export interface ConnectionFormState {
	name: string
	values: Record<string, unknown>
	cleared: Set<string>
	limits: ConnectionLimits
	allowPrivate: boolean
	timeout: number | null
	test: ConnectionTestItem | null
}

export interface ConnectionField { key: string, schema: SettingSchema }

interface ConnectionFormOptions {
	/** The connection being edited, or nothing when adding one. */
	connection: () => ConnectionItem | null | undefined
	isAdmin: () => boolean
}

export function isLocalService(s: ConnectionService | null | undefined) {
	return s?.hosting === 'local' || s?.hosting === 'self-hosted'
}

function blank(): ConnectionFormState {
	return { name: '', values: {}, cleared: new Set(), limits: { perMinute: null, perDay: null, concurrent: null, tokensPerDay: null }, allowPrivate: false, timeout: null, test: null }
}

function plainSettings(c: ConnectionItem) {
	return Object.fromEntries(Object.entries(c.settings).filter(([, v]) => !isSecretValue(v)))
}

function normalized(values: Record<string, unknown>) {
	return Object.fromEntries(Object.entries(values).filter(([, v]) => v !== '' && v !== null && v !== undefined).sort(([a], [b]) => a.localeCompare(b)))
}

function hostOf(address: string | null | undefined) {
	if (!address) return undefined
	try {
		return new URL(address).host
	}
	catch {
		return undefined
	}
}

/** The settings form of one connection: its service, values and secrets, and testing and saving them. */
export function useConnectionForm(o: ConnectionFormOptions) {
	const { t } = useI18n()
	const notifyError = useErrorToast()
	const { connections, types, serviceOf, upsert } = useConnections()

	const service = ref<ConnectionService | null>(null)
	const form = ref<ConnectionFormState>(blank())
	const drafts = new Map<string, ConnectionFormState>()
	const issues = ref<ValidationIssue[]>([])
	const testing = ref(false)
	const saving = ref(false)

	const editing = computed(() => !!o.connection())
	const type = computed(() => types.value.find(x => x.id === service.value?.typeId))
	const required = computed(() => new Set([...type.value?.settings.required ?? [], ...editing.value ? [] : service.value?.required ?? []]))
	const isAi = computed(() => !!type.value?.provides.some(p => p.id === 'ai.chat'))
	const localService = computed(() => isLocalService(service.value))

	function uniqueName(base: string) {
		const taken = new Set(connections.value.map(c => c.name.toLowerCase()))
		if (!taken.has(base.toLowerCase())) return base
		let n = 2
		while (taken.has(`${base} ${n}`.toLowerCase())) n++
		return `${base} ${n}`
	}

	/** Starts over: the edited connection's saved values, or no service when adding. */
	function reset() {
		drafts.clear()
		issues.value = []
		const c = o.connection()
		if (!c) {
			service.value = null
			return
		}
		service.value = serviceOf(c) ?? null
		form.value = {
			name: c.name,
			values: plainSettings(c),
			cleared: new Set(),
			limits: { tokensPerDay: null, ...c.limits },
			allowPrivate: c.allowPrivateNetwork,
			timeout: c.timeoutSeconds,
			test: c.lastTest,
		}
	}

	/** Chooses the service to add. Each service keeps its own draft until the next reset. */
	function pick(s: ConnectionService) {
		service.value = s
		form.value = drafts.get(s.key) ?? { ...blank(), name: uniqueName(s.name), values: structuredClone(toRaw(s.settings)), allowPrivate: o.isAdmin() && isLocalService(s) }
		drafts.set(s.key, form.value)
		issues.value = []
	}

	const fields = computed<ConnectionField[]>(() => Object.entries(type.value?.settings.properties ?? {}).map(([key, schema]) => ({ key, schema })))

	function isAdvanced(f: ConnectionField) {
		if (service.value?.advanced.includes(f.key)) return true
		if (service.value?.primary.includes(f.key)) return false
		return !!f.schema['x-advanced']
	}

	const primary = computed(() => {
		const list = fields.value.filter(f => !isAdvanced(f))
		const hosted = service.value?.hosting === 'hosted' || service.value?.hosting === 'gateway'
		if (!hosted) return list
		const asked = service.value?.required ?? []
		const rank = (f: ConnectionField) => asked.includes(f.key) ? asked.indexOf(f.key) : f.schema['x-secret'] ? asked.length : asked.length + 1
		return [...list].sort((a, b) => rank(a) - rank(b))
	})
	const advanced = computed(() => fields.value.filter(isAdvanced))
	const firstSecret = computed(() => primary.value.find(f => f.schema['x-secret'])?.key)

	function secretSet(key: string) {
		const stored = o.connection()?.settings[key]
		return isSecretValue(stored) && stored.set && !form.value.cleared.has(key)
	}

	function clearSecret(key: string) {
		form.value.cleared = new Set([...form.value.cleared, key])
		delete form.value.values[key]
	}

	function keepSecret(key: string) {
		const next = new Set(form.value.cleared)
		next.delete(key)
		form.value.cleared = next
	}

	function issueFor(key: string) {
		return issues.value.find(i => i.path === `/${key}` || i.path?.startsWith(`/${key}/`))?.message
	}

	const advancedIssue = computed(() => issues.value.some(i => advanced.value.some(f => i.path?.startsWith(`/${f.key}`))))

	/** Every setting of the type. A blank secret keeps the stored one unless it was cleared. */
	function settingsBody() {
		const settings: Record<string, unknown> = {}
		for (const { key, schema } of fields.value) {
			const value = form.value.values[key]
			if (schema['x-secret']) settings[key] = form.value.cleared.has(key) && !value ? null : value ?? ''
			else settings[key] = value === '' || value === undefined ? null : value
		}
		return settings
	}

	const settingsChanged = computed(() => {
		const c = o.connection()
		return !c
			|| form.value.cleared.size > 0
			|| JSON.stringify(normalized(form.value.values)) !== JSON.stringify(normalized(plainSettings(c)))
			|| fields.value.some(f => f.schema['x-secret'] && !!form.value.values[f.key])
			|| (form.value.timeout ?? null) !== (c.timeoutSeconds ?? null)
	})

	const draft = computed<ConnectionDraft | undefined>(() => service.value && !editing.value
		? { typeId: service.value.typeId, presetId: service.value.presetId, settings: settingsBody(), allowPrivateNetwork: o.isAdmin() ? form.value.allowPrivate : undefined, timeoutSeconds: form.value.timeout }
		: undefined)

	/** The host requests go to: the first address setting, or the saved endpoint while nothing changed. */
	const host = computed(() => {
		const address = Object.entries(form.value.values).find(([key, v]) => typeof v === 'string' && /^https?:\/\//.test(v) && fields.value.some(f => f.key === key))?.[1] as string | undefined
		if (address) return hostOf(address)
		return settingsChanged.value ? undefined : hostOf(o.connection()?.endpoint)
	})

	function defaultChanged(key: string) {
		return ((form.value.values[key] as string | undefined) || undefined) !== ((o.connection()?.settings[key] as string | undefined) || undefined)
	}

	const modelChanges = computed(() => editing.value && isAi.value
		? { chat: defaultChanged('defaultModel'), decide: defaultChanged('defaultDecisionModel'), extract: defaultChanged('defaultExtractionModel') }
		: { chat: false, decide: false, extract: false })

	function body() {
		const limits = form.value.limits
		return {
			name: form.value.name.trim(),
			settings: settingsBody(),
			limits: { perMinute: limits.perMinute || null, perDay: limits.perDay || null, concurrent: limits.concurrent || null, tokensPerDay: isAi.value ? limits.tokensPerDay || null : null },
			allowPrivateNetwork: o.isAdmin() ? form.value.allowPrivate : undefined,
			timeoutSeconds: editing.value ? form.value.timeout ?? 0 : form.value.timeout || null,
		}
	}

	function fail(e: unknown, title: string) {
		const problem = (e as { data?: { args?: { issues?: ValidationIssue[] } } }).data
		issues.value = problem?.args?.issues ?? []
		notifyError(title, e)
	}

	/** Tests the saved connection, or the form's values once they differ from it. */
	async function test() {
		const s = service.value
		const c = o.connection()
		const target = form.value
		if (!s) return
		testing.value = true
		issues.value = []
		try {
			if (c && !settingsChanged.value) {
				const tested = (await Api.testConnection({ path: { id: c.id } })).data as ConnectionItem
				upsert(tested)
				target.test = tested.lastTest
			}
			else {
				target.test = (await Api.testDraftConnection({
					body: {
						typeId: s.typeId,
						presetId: c ? undefined : s.presetId,
						connectionId: c?.id,
						settings: settingsBody(),
						allowPrivateNetwork: o.isAdmin() ? form.value.allowPrivate : undefined,
						timeoutSeconds: form.value.timeout ?? (c ? 0 : null),
					},
				})).data as ConnectionTestItem
			}
		}
		catch (e) {
			fail(e, t('connections.testError'))
		}
		finally {
			testing.value = false
		}
	}

	/** Creates or updates the connection. Returns it, or null when saving failed. */
	async function save() {
		const s = service.value
		const c = o.connection()
		if (!s) return null
		saving.value = true
		issues.value = []
		try {
			const item = (c
				? await Api.updateConnection({ path: { id: c.id }, body: body() })
				: await Api.createConnection({ body: { typeId: s.typeId, presetId: s.presetId, ...body() } })).data as ConnectionItem
			upsert(item)
			return item
		}
		catch (e) {
			fail(e, t(c ? 'connections.saveError' : 'connections.createError'))
			return null
		}
		finally {
			saving.value = false
		}
	}

	return {
		service, form, issues, testing, saving, editing, type, required, isAi, localService,
		reset, pick, primary, advanced, firstSecret, secretSet, clearSecret, keepSecret, issueFor, advancedIssue,
		settingsChanged, draft, host, modelChanges, test, save,
	}
}
