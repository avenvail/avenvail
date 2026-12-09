<template>
	<UApp>
		<NuxtLoadingIndicator />
		<a href="#content" class="sr-only focus:not-sr-only focus:fixed focus:top-3 focus:start-3 focus:z-[60] focus:rounded-md focus:bg-default focus:px-3 focus:py-2 focus:text-sm focus:font-medium focus:text-highlighted focus:ring-2 focus:ring-primary">
			Skip to content
		</a>
		<AppHeader />
		<NuxtLayout>
			<NuxtPage />
		</NuxtLayout>
		<ClientOnly>
			<LazyUContentSearch :key="searchShortcut" :files="files" :navigation="navigation" :shortcut="searchShortcut" placeholder="Search documentation" />
		</ClientOnly>
	</UApp>
</template>

<script setup lang="ts">
const { data: navigation } = await useAsyncData('navigation', () => queryCollectionNavigation('docs', ['section']))
const { data: files } = useLazyAsyncData('search', () => queryCollectionSearchSections('docs'), { server: false })

const route = useRoute()
const site = useSiteConfig()
const canonical = computed(() => `${site.url}${route.path === '/' ? '/' : route.path.replace(/\/$/, '')}`)

useSeoMeta({ titleTemplate: title => title ? `${title} - Avenvail docs` : 'Avenvail docs', ogUrl: canonical })
useHead({ link: [{ rel: 'canonical', href: canonical }] })

provide('navigation', navigation)

const searchShortcut = computed(() => route.path.replace(/\/$/, '') === '/api' ? '' : 'meta_k')
</script>
