<template>
	<UApp :locale="uiLocale" :dir="dir">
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

const dir = computed(() => textDirection(locale.value))

useHead({ htmlAttrs: { lang: () => locale.value, dir } })
</script>
