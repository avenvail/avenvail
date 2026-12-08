<template>
	<UApp :locale="uiLocale">
		<NuxtLayout>
			<NuxtPage />
		</NuxtLayout>
	</UApp>
</template>

<script setup lang="ts">
import { en } from '@nuxt/ui/locale'
import { uiLocales } from '#build/ui-locales'
import { textDirection } from '~~/i18n/locales'

const { locale } = useI18n()
const uiLocale = computed(() => uiLocales[locale.value as keyof typeof uiLocales] ?? en)

useHead({ htmlAttrs: { lang: () => locale.value, dir: () => textDirection(locale.value) } })
</script>
