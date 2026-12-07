<template>
	<footer class="border-t border-default">
		<div class="mx-auto flex max-w-[calc(var(--site-wide)+3rem)] flex-col gap-6 px-4 py-10 text-sm sm:flex-row sm:items-center sm:px-6">
			<div class="flex items-center gap-3">
				<AppLogo />
				<span class="text-muted">Open source under the <a :href="links.license" class="underline decoration-(--ui-border-accented) underline-offset-4 hover:text-highlighted">AGPL-3.0 license</a></span>
			</div>
			<nav aria-label="Footer" class="flex flex-wrap gap-x-5 gap-y-2 text-muted sm:ms-auto">
				<a v-for="link in items" :key="link.label" :href="link.href" class="hover:text-highlighted">{{ link.label }}</a>
			</nav>
		</div>
	</footer>
</template>

<script setup lang="ts">
const { links } = useAppConfig()
const items = [
	{ label: 'Workflows', href: '/workflows' },
	{ label: 'Why Avenvail', href: '/why' },
	{ label: 'Documentation', href: links.docs },
	{ label: 'Comparisons', href: links.comparisons },
	{ label: 'Releases', href: links.releases },
	{ label: 'API reference', href: links.api },
	{ label: 'Security', href: links.security },
	{ label: 'Privacy', href: '/privacy' },
	{ label: 'GitHub', href: links.github },
]
</script>
