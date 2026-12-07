<template>
	<UDashboardPanel id="settings" :ui="{ body: 'lg:py-8' }">
		<template #header>
			<UDashboardNavbar :title="t('nav.settings')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>

			<UDashboardToolbar class="lg:hidden">
				<UDropdownMenu :items="menuItems" :content="{ align: 'start' }" :ui="{ content: 'w-(--reka-dropdown-menu-trigger-width) min-w-56' }">
					<UButton
						color="neutral"
						variant="outline"
						:icon="current?.icon"
						trailing-icon="i-lucide-chevron-down"
						class="w-full sm:w-72"
						:ui="{ trailingIcon: 'ms-auto' }"
						data-testid="settings-page-menu"
					>
						{{ current?.label ?? t('nav.settings') }}
					</UButton>
				</UDropdownMenu>
			</UDashboardToolbar>
		</template>

		<template #body>
			<div class="flex gap-10">
				<div class="hidden lg:block w-48 shrink-0">
					<UNavigationMenu :items="sideItems" orientation="vertical" :aria-label="t('nav.settings')" :ui="{ label: 'text-meta text-muted px-2.5 pt-3 pb-1 first:pt-0' }" />
				</div>
				<div class="min-w-0 w-full max-w-4xl space-y-6">
					<UAlert
						v-if="demoAccess"
						color="info"
						variant="subtle"
						icon="i-lucide-flask-conical"
						:title="t(`demo.settings.${demoAccess}Title`)"
						:description="t(`demo.settings.${demoAccess}Body`)"
						data-testid="demo-settings-notice"
					/>
					<fieldset :disabled="!!demoAccess" class="min-w-0">
						<NuxtPage />
					</fieldset>
				</div>
			</div>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { DropdownMenuItem, NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const groups = useSettingsNav()
const route = useRoute()
const { demo } = useRuntimeConfig().public
const demoAccess = computed(() => demo ? demoSettingsAccessFor(route.path) : null)

const sideItems = computed<NavigationMenuItem[][]>(() => groups.value.map(g => [
	{ label: g.label, type: 'label' as const },
	...g.items,
]))
const current = computed(() => groups.value.flatMap(g => g.items).find(i => route.path === i.to || route.path.startsWith(`${i.to}/`)))
const menuItems = computed<DropdownMenuItem[][]>(() => groups.value.map(g => [
	{ label: g.label, type: 'label' as const },
	...g.items.map(i => ({ ...i, active: i.to === current.value?.to })),
]))
</script>
