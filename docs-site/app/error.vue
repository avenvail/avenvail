<template>
	<UApp>
		<AppHeader />
		<main id="content">
			<UError :error="error" />
		</main>
		<ClientOnly>
			<LazyUContentSearch :files="files" :navigation="navigation" />
		</ClientOnly>
	</UApp>
</template>

<script setup lang="ts">
import type { NuxtError } from '#app'

defineProps<{ error: NuxtError }>()

useSeoMeta({ title: 'Page not found' })

const { data: navigation } = await useAsyncData('navigation', () => queryCollectionNavigation('docs', ['section']))
const { data: files } = useLazyAsyncData('search', () => queryCollectionSearchSections('docs'), { server: false })

provide('navigation', navigation)
</script>
