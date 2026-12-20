import * as Api from '~/api/generated'

export interface PickerIntegration {
	key: string
	name: string
	logo: string
	count: number
}

/**
 * The steps a picker offers. With `filters`, every list it returns (categories and their counts, featured steps, search)
 * only holds steps that match them; `entries` always holds them all.
 */
export function useNodePicker(context: MaybeRefOrGetter<PickerContext>, filters: MaybeRefOrGetter<NodePickerFilters> = noFilters) {
	const { t, te, locale } = useI18n()
	const collator = computed(() => nameCollator(locale.value))
	const catalogue = useWorkflowNodes()
	const connectionStore = useConnections()
	const recent = useRecentNodes()
	const { value: instance, loaded: instanceLoaded, refresh: refreshInstance } = useSharedCache('instance-connections', async () => (await Api.listInstanceConnections()).data.items as InstanceConnection[], (): InstanceConnection[] => [])

	function categoryLabel(id: string) {
		return te(`automations.categories.${id}`) ? t(`automations.categories.${id}`) : id
	}

	function list(key: string) {
		return te(key, 'en') ? t(key).split(',').map(s => s.trim()).filter(Boolean) : []
	}

	const pending = ref(true)

	function status(need: ConnectionNeed) {
		return connectionStatus(
			need,
			connectionStore.loaded.value ? o => connectionStore.fitting(o.capability, o.version, o.features).length > 0 : null,
			instanceLoaded.value ? instance.value : null,
		)
	}

	const services = computed<IntegrationService[]>(() => connectionStore.services.value.map((s) => {
		const type = connectionStore.type(s.typeId)
		const features = Object.fromEntries((type?.provides ?? []).map(p => [p.key, p.features]))
		return { key: s.key, typeId: s.typeId, presetId: s.presetId, capabilities: s.capabilities ?? Object.keys(features), features }
	}))

	const integrationInfo = computed(() => new Map(connectionStore.services.value.map(s => [s.key, { name: s.name, logo: s.logo || 'i-lucide-plug' }])))

	function serviceKey(item: { typeId: string, presetId: string | null }) {
		return connectionStore.serviceOf(item)?.key ?? item.typeId
	}

	/** The integrations whose connections already serve the need: the person's own, or an instance default for an optional one. */
	function readyVia(need: ConnectionNeed) {
		const via = new Set<string>()
		for (const o of need.options) {
			for (const c of connectionStore.loaded.value ? connectionStore.fitting(o.capability, o.version, o.features) : []) via.add(serviceKey(c))
			if (!need.optional || !instanceLoaded.value) continue
			const item = instance.value.find(i => i.key === `${o.capability}@${o.version}`)
			item?.offers.forEach((features, i) => {
				const service = item.services?.[i]
				if (service && o.features.every(f => features.includes(f))) via.add(serviceKey(service))
			})
		}
		return [...via]
	}

	function reasonText(u: Unavailable | null) {
		if (!u) return ''
		if (u.reason === 'admin-only') return t('automations.picker.adminOnly')
		const kinds = u.kinds.map(k => te(`automations.picker.kindNames.${k}`) ? t(`automations.picker.kindNames.${k}`) : k)
		return t('automations.picker.onlyKind', { kind: kinds.join(', ') })
	}

	const entries = computed<PickerEntry[]>(() => {
		const ctx = toValue(context)
		return pickerNodes(catalogue.nodes.value, ctx.kind).map((node) => {
			const unavailable = unavailability(node, ctx)
			const connections = connectionNeeds(node)
			const i18nAliases = list(`automationNodes.${node.id}.aliases`)
			return {
				node,
				name: catalogue.nodeName(node),
				description: catalogue.nodeDescription(node),
				category: node.category,
				categoryLabel: categoryLabel(node.category),
				aliases: i18nAliases.length ? i18nAliases : node.aliases ?? [],
				keywords: [...catalogue.nodeKeywords(node).split(/\s+/).filter(Boolean), ...node.keywords ?? []],
				unavailable,
				connections,
				needs: connections.map(need => ({
					name: need.options.map(o => connectionStore.capabilityName(o.capability, o.version)).join(` ${t('automations.picker.or')} `),
					status: status(need),
					integrations: needIntegrations(need, services.value),
					readyVia: readyVia(need),
				})),
				reason: reasonText(unavailable),
				firstParty: isFirstParty(node.pluginId),
				integrationNames: [],
			}
		}).map(entry => ({ ...entry, integrationNames: [...new Set(entry.needs.flatMap(n => n.integrations))].map(k => integrationInfo.value.get(k)?.name ?? k) }))
	})

	/** Entries that match the filters. With integrations chosen, their connection dots say whether a chosen integration serves them. */
	const visible = computed(() => {
		const f = toValue(filters)
		if (!anyFilters(f)) return entries.value
		const matching = entries.value.filter(e => matchesFilters(e, f))
		if (!f.integrations.length) return matching
		return matching.map(e => ({ ...e, needs: e.needs.map(n => ({ ...n, status: needStatus(n, f.integrations) })) }))
	})

	/** Every category with any step, by name, counting the steps that match the filters and `query`. */
	function categoriesFor(query = '') {
		const matching = query.trim() ? search(query) : visible.value
		return [...new Set(entries.value.map(e => e.category))]
			.map(id => ({ id, label: categoryLabel(id), icon: nodeCategoryIcons[id] ?? 'i-lucide-puzzle', count: matching.filter(e => e.category === id).length }))
			.sort((a, b) => collator.value.compare(a.label, b.label))
	}

	const categories = computed(() => categoriesFor())

	function byCategory(category: string) {
		return visible.value.filter(e => e.category === category)
			.sort((a, b) => Number(!!a.unavailable) - Number(!!b.unavailable) || collator.value.compare(a.name, b.name))
	}

	const recentEntries = computed(() => recent.ids.value
		.map(id => visible.value.find(e => e.node.id === id))
		.filter((e): e is PickerEntry => !!e && !e.unavailable))

	const fits = (entry: PickerEntry) => consumes(entry.node, toValue(context).sourceOutputs)

	/**
	 * Steps the previous step names for the port the new one follows, in its order, then, after its `next` port, steps that take one
	 * of its outputs. Nothing after an error port, or after a branch such as No speech where the outputs may be missing.
	 */
	const suggested = computed(() => {
		const ctx = toValue(context)
		const port = ctx.sourcePort ?? 'next'
		if (port === errorPort) return []
		const named = catalogue.nodes.value.find(n => n.id === ctx.sourceNode && n.latest)?.suggestedNext[port] ?? []
		const usable = visible.value.filter(e => !e.unavailable)
		const first = named.map(id => usable.find(e => e.node.id === id)).filter((e): e is PickerEntry => !!e)
		const rest = port === 'next' ? usable.filter(e => !named.includes(e.node.id) && fits(e)).sort((a, b) => a.name.localeCompare(b.name)) : []
		return [...first, ...rest]
	})

	/** Suggestions, then recently used steps that aren't among them, each at most `limit` long. */
	function featured(limit: number) {
		const picks = suggested.value.slice(0, limit)
		const taken = new Set(picks.map(e => e.node.id))
		return { suggested: picks, recent: recentEntries.value.filter(e => !taken.has(e.node.id)).slice(0, limit) }
	}

	function search(query: string, category: string | null = null, from: PickerEntry[] = visible.value) {
		return searchEntries(category ? from.filter(e => e.category === category) : from, query, fits)
	}

	/**
	 * The integrations that can serve a step in the category, by name, each counting the steps the filters would show with only
	 * it chosen. Chosen integrations stay listed even when nothing matches them.
	 */
	function integrations(category: string | null, query = '') {
		const f = toValue(filters)
		const inCategory = category ? entries.value.filter(e => e.category === category) : entries.value
		const keys = new Set([...inCategory.flatMap(e => e.needs.flatMap(n => n.integrations)), ...f.integrations])
		const matching = query.trim() ? search(query, category, inCategory) : inCategory
		return [...keys].map((key): PickerIntegration => ({
			key,
			name: integrationInfo.value.get(key)?.name ?? key,
			logo: integrationInfo.value.get(key)?.logo ?? 'i-lucide-plug',
			count: matching.filter(e => matchesFilters(e, { availability: f.availability, integrations: [key] })).length,
		})).sort((a, b) => collator.value.compare(a.name, b.name))
	}

	function integrationName(key: string) {
		return integrationInfo.value.get(key)?.name ?? key
	}

	async function prepare() {
		pending.value = true
		await Promise.all([
			catalogue.load(),
			recent.load(),
			connectionStore.ensure().catch(() => {}),
			refreshInstance().catch(() => { instanceLoaded.value = false }),
		])
		pending.value = false
	}

	return { entries, visible, pending, categories, categoriesFor, categoryLabel, byCategory, recent: recentEntries, suggested, featured, search, integrations, integrationName, prepare, use: recent.use }
}
