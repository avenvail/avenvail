<template>
	<header class="sticky top-0 z-40 border-b border-transparent bg-default/90 backdrop-blur-sm transition-colors" :class="{ 'border-default!': scrolled }">
		<div class="mx-auto flex h-14 max-w-[calc(var(--site-wide)+3rem)] items-center gap-6 px-4 sm:px-6">
			<NuxtLink to="/" aria-label="Avenvail home" class="rounded-sm focus-visible:outline-2 focus-visible:outline-offset-4 focus-visible:outline-primary">
				<AppLogo />
			</NuxtLink>
			<span class="hidden items-center gap-3 text-sm text-muted xl:flex">
				<span class="h-4 w-px bg-(--ui-border-accented)" aria-hidden="true" />Open-source, self-hosted file library
			</span>
			<nav aria-label="Main" class="ms-auto hidden items-center gap-1 text-sm lg:flex">
				<a v-for="link in links" :key="link.label" :href="link.href" class="rounded-md px-3 py-1.5 text-muted transition-colors hover:text-highlighted focus-visible:outline-2 focus-visible:outline-primary">{{ link.label }}</a>
			</nav>
			<div class="ms-auto flex items-center gap-2 lg:ms-0">
				<UColorModeButton color="neutral" variant="ghost" />
				<UButton to="/#install" label="Install" color="neutral" variant="solid" size="sm" class="hidden lg:inline-flex" />
				<UDropdownMenu :items="menu" :content="{ align: 'end' }" class="lg:hidden">
					<UButton icon="i-lucide-menu" color="neutral" variant="ghost" aria-label="Menu" />
				</UDropdownMenu>
			</div>
		</div>
	</header>
</template>

<script setup lang="ts">
import workflows from '#workflow-library'

const { links: urls } = useAppConfig()

const links = [
	...(workflows.length ? [{ label: 'Workflows', href: '/workflows' }] : []),
	{ label: 'Why Avenvail', href: '/why' },
	{ label: 'Compare', href: urls.comparisons },
	{ label: 'Demo', href: urls.demo },
	{ label: 'Docs', href: urls.docs },
	{ label: 'Changelog', href: urls.releases },
	{ label: 'GitHub', href: urls.github },
]
const menu = [...links, { label: 'Install', href: '/#install' }].map(link => ({ label: link.label, to: link.href }))

const scrolled = ref(false)
onMounted(() => {
	const update = () => scrolled.value = window.scrollY > 8
	update()
	window.addEventListener('scroll', update, { passive: true })
	onBeforeUnmount(() => window.removeEventListener('scroll', update))
})
</script>
