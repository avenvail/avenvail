<template>
	<UDashboardPanel id="settings" :ui="{ body: 'lg:py-8' }">
		<template #header>
			<UDashboardNavbar :title="t('nav.settings')">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
			</UDashboardNavbar>

			<UDashboardToolbar class="lg:hidden">
				<UNavigationMenu :items="barItems" highlight class="-mx-1 flex-1 overflow-x-auto" :ui="{ linkLabel: 'overflow-visible whitespace-nowrap' }" :aria-label="t('nav.settings')" />
			</UDashboardToolbar>
		</template>

		<template #body>
			<div class="flex gap-10">
				<div class="hidden lg:block w-48 shrink-0">
					<UNavigationMenu :items="sideItems" orientation="vertical" :aria-label="t('nav.settings')" :ui="{ label: 'text-meta text-muted px-2.5 pt-3 pb-1 first:pt-0' }" />
				</div>
				<div class="min-w-0 w-full max-w-3xl space-y-6">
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
import type { NavigationMenuItem } from '@nuxt/ui'

const { t } = useI18n()
const groups = useSettingsNav()
const route = useRoute()
const { demo } = useRuntimeConfig().public
const demoAccess = computed(() => demo ? demoSettingsAccessFor(route.path) : null)

const sideItems = computed<NavigationMenuItem[][]>(() => groups.value.map(g => [
	{ label: g.label, type: 'label' as const },
	...g.items,
]))
const barItems = computed<NavigationMenuItem[][]>(() => groups.value.map(g => g.items.map(({ icon: _, ...i }) => i)))
</script>
