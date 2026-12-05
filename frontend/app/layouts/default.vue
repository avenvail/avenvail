<template>
	<UDashboardGroup storage="local" storage-key="avenvail.dashboard" unit="rem">
		<UDashboardSidebar
			id="main"
			v-model:open="open"
			collapsible
			resizable
			:min-size="12"
			:default-size="14"
			:max-size="16"
			class="bg-muted"
			:ui="{ footer: 'lg:border-t lg:border-default' }"
		>
			<template #header="{ collapsed }">
				<NuxtLink to="/" class="flex rounded-md" :class="{ 'mx-auto': collapsed }" :aria-label="t('nav.home')">
					<AppLogo :wordmark="!collapsed" />
				</NuxtLink>
			</template>

			<template #default="{ collapsed }">
				<UDashboardSearchButton :collapsed="collapsed" :label="t('search.button')" class="bg-transparent ring-default" />
				<UNavigationMenu
					:collapsed="collapsed"
					:items="mainItems(collapsed)"
					orientation="vertical"
					tooltip
					:ui="{ label: 'text-xs/5 font-medium text-muted px-2.5 pt-1 pb-1', separator: collapsed ? 'mx-2 h-px bg-border' : 'h-0 bg-transparent' }"
					:aria-label="t('nav.main')"
					data-testid="nav-main"
				/>
				<UNavigationMenu :collapsed="collapsed" :items="bottomItems" orientation="vertical" tooltip :aria-label="t('nav.secondary')" class="mt-auto" data-testid="nav-bottom" />
			</template>

			<template #footer="{ collapsed }">
				<UserMenu :collapsed="collapsed" />
			</template>
		</UDashboardSidebar>

		<AppSearch />

		<slot />
	</UDashboardGroup>
</template>

<script setup lang="ts">
import type { NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const open = ref(false)
const { designSystem } = useRuntimeConfig().public
const route = useRoute()
const docs = useDocs()
const quarantine = useQuarantineCount()
useLiveSharedState()
const current = computed(() => navDestination(route.path))
onMounted(() => { quarantine.refresh() })
watch(() => route.path, () => { if (route.path.startsWith('/automations')) quarantine.refresh() })

function close() {
	open.value = false
}

function link(destination: NavDestination, label: string, icon: string, to: string): NavigationMenuItem {
	return { label, 'aria-label': label, icon, to, 'active': current.value === destination, 'onSelect': close }
}

function mainItems(collapsed: boolean): NavigationMenuItem[][] {
	const waiting = quarantine.count.value
	return [
		[
			{ label: t('nav.library'), type: 'label' },
			link('files', t('nav.files'), 'i-lucide-files', '/'),
			link('duplicates', t('nav.duplicates'), 'i-lucide-copy', '/duplicates'),
			link('trash', t('nav.trash'), 'i-lucide-trash-2', '/trash'),
		],
		[
			{ label: t('nav.sharing'), type: 'label' },
			link('shares', t('nav.shares'), 'i-lucide-link', '/shares'),
			link('uploadRequests', t('nav.uploadRequests'), 'i-lucide-inbox', '/upload-requests'),
		],
		[
			{ label: t('nav.automation'), type: 'label' },
			link('workflows', t('nav.workflows'), 'i-lucide-workflow', '/automations'),
			link('connections', t('nav.connections'), 'i-lucide-plug', '/automations/connections'),
			{
				...link('quarantine', t('nav.quarantine'), 'i-lucide-shield-alert', '/automations/quarantine'),
				'aria-label': !waiting ? t('nav.quarantine') : collapsed ? t('nav.quarantineWaiting', { count: waiting }) : undefined,
				'badge': waiting ? { label: String(waiting), color: 'warning' as const, variant: 'subtle' as const } : undefined,
			},
		],
	]
}

const bottomItems = computed<NavigationMenuItem[]>(() => [
	link('settings', t('nav.settings'), 'i-lucide-settings', '/settings'),
	...(designSystem ? [link('designSystem', t('nav.designSystem'), 'i-lucide-palette', '/design-system')] : []),
	{ 'label': t('nav.docs'), 'aria-label': t('nav.docs'), 'icon': 'i-lucide-book-open', 'to': docs(), 'target': '_blank' },
])
</script>
