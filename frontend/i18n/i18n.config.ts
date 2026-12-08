import { pluralRule } from './locales'

export default defineI18nConfig(() => ({
	fallbackLocale: 'en',
	pluralRules: Object.fromEntries(useRuntimeConfig().public.locales.filter(code => code !== 'en').map(code => [code, pluralRule(code)])),
}))
