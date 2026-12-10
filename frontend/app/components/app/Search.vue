<template>
	<UDashboardSearch
		v-model:search-term="searchTerm"
		:groups="groups"
		:loading="loading"
		:title="t('search.button')"
		:description="t('search.description')"
		:placeholder="t('search.placeholder')"
		:fuse="{ resultLimit: 12 }"
	>
		<template #file-description="{ item }">
			<span v-if="item.match" class="truncate" :title="item.description" data-testid="palette-snippet" :data-kind="item.match.kind">
				<span class="text-dimmed">{{ matchLabel(item.match) }}: </span>
				<template v-for="(part, i) in item.match.parts" :key="i">
					<mark v-if="part.hit" class="bg-transparent text-highlighted font-medium">{{ part.text }}</mark>
					<template v-else>
						{{ part.text }}
					</template>
				</template>
			</span>
		</template>
		<template #empty="{ searchTerm: q }">
			{{ loading ? t('search.searching') : invalid ? t('search.invalid', { problem: invalid }) : t('search.empty', { q }) }}
		</template>
	</UDashboardSearch>
</template>

<script setup lang="ts">
import type { CommandPaletteGroup, CommandPaletteItem } from '@nuxt/ui'

const { t } = useI18n()
const settings = useSettingsNav()
const searchTerm = ref('')
const term = ref('')
let timer: ReturnType<typeof setTimeout> | undefined
watch(searchTerm, (v) => {
	clearTimeout(timer)
	timer = setTimeout(() => { term.value = v.trim() }, 200)
})

const found = usePaletteSearch(term)
const { loading, invalid } = found
const { path } = useFolders()

/** Results never show as the current page, even when they link to the page that's open. */
function group(id: string, label: string, items: CommandPaletteItem[]): CommandPaletteGroup<CommandPaletteItem>[] {
	return items.length ? [{ id, label, ignoreFilter: true, items: items.map(i => ({ ...i, active: false })) }] : []
}

function matchLabel(m: SearchMatch) {
	return m.kind === 'tag' ? t('search.matchTag') : m.sourceName ?? ''
}

function fileItem(f: FileItem): CommandPaletteItem {
	const match = snippetMatch(f)
	return {
		label: f.name,
		suffix: formatBytes(f.size),
		icon: fileIcon(f.mimeType),
		to: withPreview(fileLocation(f), f.id),
		...(match ? { description: snippetText(match, matchLabel), match, slot: 'file' } : {}),
	}
}

const viewAll = computed<CommandPaletteItem[]>(() => found.searched.value && !found.invalid.value && (found.files.value.length || found.contents.value.length || found.partial.value)
	? [{
			label: t('search.viewAll', { q: found.searched.value }),
			suffix: found.failed.value ? t('search.incomplete') : found.total.value === null ? undefined : t('files.matching', { n: found.total.value }, found.total.value),
			icon: 'i-lucide-search',
			to: { path: '/', query: { q: found.searched.value } },
		}]
	: [])

const groups = computed<CommandPaletteGroup<CommandPaletteItem>[]>(() => [
	...group('folders', t('search.folders'), found.folders.value.map(f => ({
		label: f.name,
		suffix: path(f.parentId).map(p => p.name).join(' / ') || undefined,
		icon: 'i-lucide-folder',
		to: { path: '/', query: { folder: f.id } },
	}))),
	...group('tags', t('search.tags'), found.tags.value.map(tag => ({
		label: tag.name,
		suffix: t('tags.fileCount', { n: tag.fileCount }, tag.fileCount),
		icon: 'i-lucide-tag',
		to: { path: '/', query: { q: `tag:${quoteSearchValue(tag.name)}` } },
	}))),
	...group('files', t('search.files'), [
		...found.files.value.map(fileItem),
		...(found.contents.value.length ? [] : viewAll.value),
	]),
	...group('contents', t('search.contents'), [
		...found.contents.value.map(fileItem),
		...(found.contents.value.length ? viewAll.value : []),
	]),
	...group('workflows', t('search.workflows'), found.workflows.value.map(w => ({
		label: w.name,
		suffix: [t(`automations.kind.${w.kind}`), w.enabled ? null : t('search.off')].filter(Boolean).join(' · '),
		icon: 'i-lucide-workflow',
		to: `/automations/${w.id}`,
	}))),
	...group('connections', t('search.connections'), found.connections.value.map(c => ({
		label: c.name,
		suffix: found.typeName(c.typeId),
		icon: 'i-lucide-plug',
		to: `/automations/connections/${c.id}`,
	}))),
	...group('shares', t('search.shares'), found.shares.value.map(s => ({
		label: s.name || shareTargetLabel(listedShareTarget(s), t),
		suffix: [s.name ? shareTargetLabel(listedShareTarget(s), t) : null, s.active ? null : t('search.inactive')].filter(Boolean).join(' · ') || undefined,
		icon: 'i-lucide-link',
		to: { path: '/shares', query: { q: s.url, state: 'all' } },
	}))),
	...group('uploadRequests', t('search.uploadRequests'), found.uploadRequests.value.map(l => ({
		label: l.title,
		suffix: [l.folderId ? path(l.folderId).map(p => p.name).join(' / ') : t('folders.allFiles'), l.active ? null : t('search.inactive')].filter(Boolean).join(' · '),
		icon: 'i-lucide-inbox',
		to: { path: '/', query: l.folderId ? { folder: l.folderId } : {} },
	}))),
	...group('fields', t('search.fields'), found.fields.value.map(f => ({
		label: f.label,
		suffix: t(`fields.types.${f.type}`),
		icon: 'i-lucide-text-cursor-input',
		to: '/settings/fields',
	}))),
	{
		id: 'pages',
		label: t('search.pages'),
		items: [
			...navSections.flatMap(section => section.pages.map(p => ({ label: t(p.label), suffix: t(section.label), icon: p.icon, to: p.to }))),
			...settings.value.flatMap(g => g.items.map(i => ({ ...i, suffix: `${t('nav.settings')} · ${g.label}` }))),
		],
	},
])
</script>
