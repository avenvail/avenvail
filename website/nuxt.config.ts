import { integrations, triggerIcons } from './workflows/labels'
import workflowLibrary, { workflowPages } from './workflows/module'
import { umamiScript } from '../scripts/umami.ts'

const workflows = workflowPages()
const blocking = workflows.problems.filter(p => p.blocking)
for (const p of workflows.problems.filter(p => !p.blocking)) console.warn(`Workflow library: ${p.slug}: ${p.message}`)
if (blocking.length) throw new Error(`Workflow library:\n${blocking.map(p => `- ${p.slug}: ${p.message}`).join('\n')}`)
const workflowRoutes = workflows.pages.length ? ['/workflows', ...workflows.pages.map(p => `/workflows/${p.slug}`)] : []

const site = {
	url: 'https://avenvail.dev',
	title: 'Avenvail: self-hosted file library. Simple to start, powerful by choice.',
	description: 'Avenvail is an open-source, self-hosted file library with ShareX support, file sharing, full-text search and visual workflows. One Docker container.',
}

export default defineNuxtConfig({
	modules: ['@nuxt/eslint', '@nuxt/ui', '@nuxtjs/robots', '@nuxtjs/sitemap', [workflowLibrary, { pages: workflows.pages }]],
	devtools: { enabled: false },

	app: {
		head: {
			htmlAttrs: { lang: 'en' },
			title: site.title,
			meta: [
				{ name: 'description', content: site.description },
				{ property: 'og:type', content: 'website' },
				{ property: 'og:url', content: `${site.url}/` },
				{ property: 'og:title', content: site.title },
				{ property: 'og:description', content: site.description },
				{ property: 'og:image', content: `${site.url}/og.png` },
				{ property: 'og:image:width', content: '1200' },
				{ property: 'og:image:height', content: '630' },
				{ name: 'twitter:card', content: 'summary_large_image' },
				{ name: 'theme-color', content: '#ffffff', media: '(prefers-color-scheme: light)' },
				{ name: 'theme-color', content: '#101014', media: '(prefers-color-scheme: dark)' },
			],
			link: [
				{ rel: 'canonical', href: `${site.url}/` },
				{ rel: 'icon', href: '/favicon.ico', sizes: '48x48' },
				{ rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' },
				{ rel: 'apple-touch-icon', href: '/apple-touch-icon.png' },
			],
			script: [
				{
					type: 'application/ld+json',
					innerHTML: JSON.stringify({
						'@context': 'https://schema.org',
						'@type': 'SoftwareApplication',
						'name': 'Avenvail',
						'url': site.url,
						'description': site.description,
						'applicationCategory': 'UtilitiesApplication',
						'operatingSystem': 'Linux (Docker)',
						'license': 'https://www.gnu.org/licenses/agpl-3.0.html',
						'codeRepository': 'https://github.com/avenvail/avenvail',
						'offers': { '@type': 'Offer', 'price': '0', 'priceCurrency': 'USD' },
					}),
				},
				...umamiScript(process.env, ['avenvail.dev']),
			],
		},
	},
	css: ['@fontsource-variable/inter/wght.css', '@fontsource-variable/jetbrains-mono/wght.css', '~/assets/css/main.css'],

	site: {
		url: site.url,
		name: 'Avenvail',
		trailingSlash: false,
	},

	ui: { fonts: false },
	compatibilityDate: '2026-11-01',

	nitro: {
		preset: 'static',
		prerender: { routes: ['/', '/why', '/privacy', ...workflowRoutes], crawlLinks: true },
	},
	typescript: { strict: true },
	eslint: { config: { stylistic: { indent: 'tab' }, formatters: { css: true } } },
	icon: {
		provider: 'none',
		clientBundle: {
			scan: { globInclude: ['**/*.{vue,ts}'] },
			icons: [
				...workflows.pages.map(p => `lucide:${p.icon}`),
				...[...Object.values(integrations).map(i => i.icon), ...Object.values(triggerIcons)].map(i => i.replace(/^i-(lucide|simple-icons)-/, '$1:')),
			],
		},
	},
	sitemap: {
		credits: false,
		excludeAppSources: true,
		urls: [
			'/',
			'/why',
			'/privacy',
			...workflowRoutes.slice(0, 1),
			...workflows.pages.filter(p => p.published).map(p => p.lastmod ? { loc: `/workflows/${p.slug}`, lastmod: p.lastmod } : `/workflows/${p.slug}`),
		],
	},
})
