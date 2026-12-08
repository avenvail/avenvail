import { fileURLToPath } from 'node:url'
import { umamiScript } from '../scripts/umami.ts'
import { redirects } from './redirects'
import { sitemapUrls } from './sitemap'

const contentDir = fileURLToPath(new URL('./content', import.meta.url))

export default defineNuxtConfig({
	modules: ['@nuxt/eslint', '@nuxt/ui', '@nuxt/content', '@nuxtjs/robots', '@nuxtjs/sitemap'],
	devtools: { enabled: false },

	app: {
		head: {
			htmlAttrs: { lang: 'en' },
			link: [
				{ rel: 'icon', href: '/favicon.ico', sizes: '48x48' },
				{ rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' },
				{ rel: 'apple-touch-icon', href: '/apple-touch-icon.png' },
			],
			script: umamiScript(process.env, ['docs.avenvail.dev']),
		},
	},
	css: ['@fontsource-variable/inter/wght.css', '@fontsource-variable/jetbrains-mono/wght.css', '~/assets/css/main.css'],

	site: {
		url: 'https://docs.avenvail.dev',
		name: 'Avenvail docs',
		trailingSlash: false,
	},

	content: {
		build: {
			markdown: {
				toc: { depth: 3, searchDepth: 2 },
				highlight: { theme: { default: 'github-light', dark: 'github-dark' }, langs: ['json', 'bash', 'yaml'] },
				rehypePlugins: {
					'rehype-external-links': { options: { target: '_blank', rel: ['noopener', 'noreferrer'] } },
				},
			},
		},
		experimental: { sqliteConnector: 'native' },
	},

	ui: { fonts: false },

	routeRules: Object.fromEntries(Object.entries(redirects).map(([from, to]) => [from, { redirect: { to, statusCode: 301 } }])),
	compatibilityDate: '2026-11-01',

	nitro: {
		preset: 'static',
		prerender: { routes: ['/', '/api', '/_redirects', ...Object.keys(redirects), ...sitemapUrls(contentDir).map(url => url.loc)], crawlLinks: true },
	},
	typescript: { strict: true },
	eslint: { config: { stylistic: { indent: 'tab' }, formatters: { css: true } } },
	icon: {
		provider: 'none',
		clientBundle: {
			scan: { globInclude: ['**/*.{vue,ts,md,yml}'] },
			icons: ['lucide:rocket', 'lucide:folder', 'lucide:workflow', 'lucide:plug', 'lucide:sparkles', 'lucide:server', 'lucide:book-open', 'lucide:library', 'lucide:scale', 'lucide:braces', 'lucide:code', 'lucide:layout-grid', 'lucide:chevrons-up-down'],
		},
	},
	sitemap: {
		credits: false,
		excludeAppSources: true,
		urls: sitemapUrls(contentDir, ['/api']),
	},
})
