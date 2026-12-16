export function useNodePicker(context: MaybeRefOrGetter<PickerContext>) {
	const { t, te } = useI18n()
	const catalogue = useWorkflowNodes()
	const connectionStore = useConnections()
	const recent = useRecentNodes()

	function categoryLabel(id: string) {
		return te(`automations.categories.${id}`) ? t(`automations.categories.${id}`) : id
	}

	function list(key: string) {
		return te(key, 'en') ? t(key).split(',').map(s => s.trim()).filter(Boolean) : []
	}

	function missingConnection(need: ConnectionNeed) {
		return connectionStore.loaded.value && need.options.every(o => !connectionStore.fitting(o.capability, o.version, o.features).length)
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
				needs: connections.map(need => ({ name: need.options.map(o => connectionStore.capabilityName(o.capability, o.version)).join(` ${t('automations.picker.or')} `), missing: missingConnection(need) })),
				reason: reasonText(unavailable),
				firstParty: isFirstParty(node.pluginId),
			}
		})
	})

	const categories = computed(() => {
		const used = new Set(entries.value.map(e => e.category))
		const known = (nodeCategories as readonly string[]).filter(c => used.has(c))
		return [...known, ...[...used].filter(c => !known.includes(c)).sort()]
			.map(id => ({ id, label: categoryLabel(id), icon: nodeCategoryIcons[id] ?? 'i-lucide-puzzle', count: entries.value.filter(e => e.category === id).length }))
	})

	function byCategory(category: string) {
		return entries.value.filter(e => e.category === category)
			.sort((a, b) => Number(!!a.unavailable) - Number(!!b.unavailable) || a.name.localeCompare(b.name))
	}

	const recentEntries = computed(() => recent.ids.value
		.map(id => entries.value.find(e => e.node.id === id))
		.filter((e): e is PickerEntry => !!e && !e.unavailable))

	const fits = (entry: PickerEntry) => consumes(entry.node, toValue(context).sourceOutputs)

	/** Steps the previous step names as usual next steps, in its order, then steps that take one of its outputs. */
	const suggested = computed(() => {
		const ctx = toValue(context)
		const named = catalogue.nodes.value.find(n => n.id === ctx.sourceNode && n.latest)?.suggestedNext ?? []
		const usable = entries.value.filter(e => !e.unavailable)
		const first = named.map(id => usable.find(e => e.node.id === id)).filter((e): e is PickerEntry => !!e)
		const rest = usable.filter(e => !named.includes(e.node.id) && fits(e)).sort((a, b) => a.name.localeCompare(b.name))
		return [...first, ...rest]
	})

	function search(query: string, category: string | null = null) {
		return searchEntries(category ? entries.value.filter(e => e.category === category) : entries.value, query, fits)
	}

	async function prepare() {
		await Promise.all([
			catalogue.load(),
			recent.load(),
			connectionStore.ensure().catch(() => {}),
		])
	}

	return { entries, categories, categoryLabel, byCategory, recent: recentEntries, suggested, search, prepare, use: recent.use }
}
