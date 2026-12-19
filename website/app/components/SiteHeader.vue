<template>
	<header class="sticky top-0 z-40 border-b border-transparent bg-default/90 backdrop-blur-sm transition-colors" :class="{ 'border-default!': scrolled }">
		<div class="mx-auto flex h-14 max-w-[calc(var(--site-wide)+3rem)] items-center gap-6 px-4 sm:px-6">
			<NuxtLink to="/" aria-label="Avenvail home" class="rounded-sm focus-visible:outline-2 focus-visible:outline-offset-4 focus-visible:outline-primary">
				<AppLogo />
			</NuxtLink>
			<nav aria-label="Main" class="ms-auto hidden items-center gap-1 lg:flex">
				<UDropdownMenu :items="product" :content="{ align: 'start' }" :ui="{ content: 'w-48' }">
					<UButton
						label="Product"
						color="neutral"
						variant="link"
						trailing-icon="i-lucide-chevron-down"
						class="group"
						:ui="{ trailingIcon: 'size-4 transition-transform duration-200 group-data-[state=open]:rotate-180' }"
					/>
				</UDropdownMenu>
				<UButton v-for="link in primary" :key="link.label" :label="link.label" :to="link.to" color="neutral" variant="link" />
			</nav>
			<div class="ms-auto flex items-center gap-2 lg:ms-0">
				<USeparator orientation="vertical" class="-ms-2 me-2 hidden h-5 lg:flex" />
				<UTooltip :text="github.label">
					<UButton :to="github.to" :icon="github.icon" :aria-label="github.label" color="neutral" variant="ghost" class="hidden lg:inline-flex" />
				</UTooltip>
				<UColorModeButton color="neutral" variant="ghost" />
				<UButton :to="install.to" :label="install.label" color="neutral" variant="solid" size="sm" class="hidden lg:inline-flex" />
				<UDropdownMenu :items="mobile" :content="{ align: 'end' }" :ui="{ content: 'w-52' }" class="lg:hidden">
					<UButton icon="i-lucide-menu" color="neutral" variant="ghost" aria-label="Menu" />
				</UDropdownMenu>
			</div>
		</div>
	</header>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import workflows from '#workflow-library'

interface NavLink extends DropdownMenuItem {
	label: string
	to: string
	icon: string
}

const { links: urls } = useAppConfig()

const why: NavLink = { label: 'Why Avenvail', to: '/why', icon: 'i-lucide-lightbulb' }
const workflowLibrary: NavLink[] = workflows.length ? [{ label: 'Workflows', to: '/workflows', icon: 'i-lucide-workflow' }] : []
const compare: NavLink = { label: 'Compare', to: urls.comparisons, icon: 'i-lucide-scale' }
const changelog: NavLink = { label: 'Changelog', to: urls.releases, icon: 'i-lucide-scroll-text' }
const primary: NavLink[] = [
	{ label: 'Demo', to: urls.demo, icon: 'i-lucide-monitor-play' },
	{ label: 'Docs', to: urls.docs, icon: 'i-lucide-book-open' },
]
const github: NavLink = { label: 'GitHub', to: urls.github, icon: 'i-simple-icons-github' }
const install: NavLink = { label: 'Install', to: '/#install', icon: 'i-lucide-download' }

const product: NavLink[][] = [[why, ...workflowLibrary, compare], [changelog]]
const mobile: NavLink[][] = [primary, [why, ...workflowLibrary, compare], [changelog, github], [install]]

const scrolled = ref(false)
onMounted(() => {
	const update = () => scrolled.value = window.scrollY > 8
	update()
	window.addEventListener('scroll', update, { passive: true })
	onBeforeUnmount(() => window.removeEventListener('scroll', update))
})
</script>
