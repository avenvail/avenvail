const site = {
	url: 'https://avenvail.dev',
	title: 'Avenvail: a self-hosted file library with workflows',
	description: 'Capture, organize, share and automate your files with a self-hosted library that belongs to you.',
}

export default defineNuxtConfig({
	modules: ['@nuxt/eslint', '@nuxt/ui', '@nuxtjs/robots', '@nuxtjs/sitemap'],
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
		prerender: { routes: ['/', '/why'], crawlLinks: true },
	},
	typescript: { strict: true },
	eslint: { config: { stylistic: { indent: 'tab' }, formatters: { css: true } } },
	icon: {
		provider: 'none',
		clientBundle: { scan: { globInclude: ['**/*.{vue,ts}'] } },
	},
	sitemap: {
		credits: false,
		excludeAppSources: true,
		urls: ['/', '/why'],
	},
})
