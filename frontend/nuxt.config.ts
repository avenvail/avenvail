import { readdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import * as nuxtUiLocales from '@nuxt/ui/locale'
import { languageName, languageTag, localeFiles, uiLocaleName } from './i18n/locales'

// The dashboard is a client-rendered SPA: `nuxt generate` emits static files that the
// ASP.NET Core host serves on the same origin as the API (spec §4, docs/adr/0001).
const api = process.env.AVENVAIL_API_URL ?? 'http://localhost:5080'
const designSystem = process.env.NODE_ENV !== 'production' || process.env.AVENVAIL_DESIGN_SYSTEM === '1'
const docsUrl = process.env.AVENVAIL_DOCS_URL ?? 'https://docs.avenvail.dev'
// Workflow library templates name their Lucide icon, which the bundle has to include.
const templateIcons = readdirSync(fileURLToPath(new URL('../workflow-library', import.meta.url)), { withFileTypes: true })
	.filter(d => d.isDirectory())
	.map(d => JSON.parse(readFileSync(fileURLToPath(new URL(`../workflow-library/${d.name}/template.json`, import.meta.url)), 'utf8')).icon as string | undefined)
	.filter(Boolean)
	.map(icon => `lucide:${icon}`)
// Every file in i18n/locales is a language, so a translation needs no code change.
const localeList = localeFiles(readdirSync(fileURLToPath(new URL('./i18n/locales', import.meta.url))))
const locales = localeList.map(l => l.code)
const uiLocales = locales.map(code => [code, uiLocaleName(code, Object.keys(nuxtUiLocales))] as const)
// The public demo build: the same dashboard, with demo/ answering the API in the browser.
const demo = process.env.AVENVAIL_DEMO === '1'

export default defineNuxtConfig({
	extends: demo ? ['./demo'] : [],
	modules: ['@nuxt/eslint', '@nuxt/ui', '@nuxtjs/i18n', 'nuxt-security'],
	ssr: false,
	devtools: { enabled: false },

	app: {
		head: {
			title: 'Avenvail',
			meta: [
				{ name: 'robots', content: 'noindex' },
				{ name: 'theme-color', content: '#ffffff', media: '(prefers-color-scheme: light)' },
				{ name: 'theme-color', content: '#101014', media: '(prefers-color-scheme: dark)' },
			],
			link: [
				{ rel: 'manifest', href: '/manifest.webmanifest' },
				{ rel: 'icon', href: '/favicon.ico', sizes: '48x48' },
				{ rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' },
				{ rel: 'apple-touch-icon', href: '/apple-touch-icon.png' },
			],
		},
	},
	css: ['@fontsource-variable/inter/wght.css', '@fontsource-variable/jetbrains-mono/wght.css', '~/assets/css/main.css'],

	// Local-first: no font downloads and no runtime icon API calls. Icons are bundled.
	ui: { fonts: false },

	runtimeConfig: { public: { designSystem, docsUrl, demo, locales } },
	// Dev server is unauthenticated and exposes source; keep it off the network.
	devServer: { host: 'localhost' },
	compatibilityDate: '2026-11-01',

	// Dev only: proxy server routes so cookies, CSRF origin checks and share links behave
	// exactly as in production (one origin: http://localhost:3000).
	nitro: {
		// '/' and '/index.html' both prerender to index.html in parallel and can interleave.
		prerender: { ignore: ['/index.html'] },
		// The PDF viewer fetches these only for PDFs that need them (non-embedded fonts, CJK text, JPEG 2000/JBIG2 images, CMYK).
		publicAssets: ['cmaps', 'standard_fonts', 'wasm', 'iccs'].map(dir => ({
			dir: fileURLToPath(new URL(`node_modules/pdfjs-dist/${dir}`, import.meta.url)),
			baseURL: `/pdfjs/${dir}`,
			maxAge: 60 * 60 * 24 * 7,
		})),
		devProxy: {
			'/api': { target: `${api}/api`, changeOrigin: false },
			'/s/': { target: `${api}/s/`, changeOrigin: false },
			'/d/': { target: `${api}/d/`, changeOrigin: false },
			'/health': { target: `${api}/health`, changeOrigin: false },
		},
	},
	// demo/ is type-checked in every build, so an API change that breaks it fails CI.
	typescript: { strict: true, tsConfig: { include: ['../demo/**/*'] } },

	hooks: {
		'app:templates'(app) {
			const used = [...new Set(uiLocales.map(([, ui]) => ui ?? 'en'))]
			app.templates.push({
				filename: 'ui-locales.ts',
				write: true,
				getContents: () => [
					`import { ${used.join(', ')} } from '@nuxt/ui/locale'`,
					`export const uiLocales = { ${uiLocales.map(([code, ui]) => `${JSON.stringify(code)}: ${ui ?? 'en'}`).join(', ')} }`,
				].join('\n'),
			})
		},
		'pages:extend'(pages) {
			if (designSystem) return
			const i = pages.findIndex(p => p.path === '/design-system')
			if (i >= 0) pages.splice(i, 1)
		},
	},
	eslint: { config: { stylistic: { indent: 'tab' }, formatters: { css: true } } },

	// Share and API routes live on the backend, so locales never appear in URLs.
	i18n: {
		strategy: 'no_prefix',
		defaultLocale: 'en',
		locales: localeList.map(({ code, file }) => ({ code, language: languageTag(code), name: languageName(code), file })),
		detectBrowserLanguage: { useCookie: true, cookieKey: 'avenvail_locale', fallbackLocale: 'en' },
	},
	// Workflow node icons come from the API, so the built-in nodes' icons are listed here.
	icon: { provider: 'none', clientBundle: { scan: { globInclude: ['**/*.{vue,ts}'] }, icons: ['lucide:link-2-off', 'lucide:tag', 'lucide:split', 'lucide:copy', 'lucide:link', 'lucide:upload', 'lucide:play', 'lucide:folder-input', 'lucide:pencil', 'lucide:variable', 'lucide:dices', 'lucide:octagon-x', 'lucide:git-fork', 'lucide:trash-2', 'lucide:hourglass', 'lucide:puzzle', 'lucide:inbox', 'lucide:save', 'lucide:file-down', 'lucide:eraser', 'lucide:crop', 'lucide:scaling', 'lucide:file-image', 'lucide:file-archive', 'lucide:bell', 'lucide:box', 'lucide:message-square', 'lucide:paperclip', 'lucide:plug', 'lucide:text-cursor-input', 'lucide:webhook', 'lucide:shield-alert', 'lucide:calendar-clock', 'lucide:cloud', 'lucide:house', 'lucide:monitor', 'lucide:route', 'lucide:scan-text', 'lucide:server', 'lucide:shapes', 'lucide:sparkles', 'lucide:triangle', 'lucide:zap', 'lucide:braces', 'lucide:scan-search', 'lucide:tags', 'lucide:image', 'lucide:text-quote', 'lucide:pen-line', 'simple-icons:ollama', 'simple-icons:lmstudio', 'simple-icons:vllm', 'simple-icons:openai', 'simple-icons:anthropic', 'simple-icons:googlegemini', 'simple-icons:microsoftazure', 'simple-icons:openrouter', 'simple-icons:vercel', 'simple-icons:cloudflare', 'simple-icons:discord', 'lucide:hard-drive-upload', 'lucide:folder-output', 'simple-icons:nextcloud', 'simple-icons:owncloud', 'simple-icons:synology', 'lucide:file-text', 'simple-icons:paperlessngx', 'lucide:images', 'lucide:album', 'simple-icons:immich', 'simple-icons:homeassistant', 'lucide:cctv', 'simple-icons:googlecloud', 'simple-icons:amazonwebservices', 'simple-icons:mistralai', 'lucide:file-search', 'simple-icons:ntfy', 'lucide:bell-ring', 'lucide:megaphone', 'lucide:mail', 'lucide:mail-open', 'lucide:send', 'simple-icons:gmail', 'simple-icons:icloud', 'simple-icons:zoho', 'simple-icons:protonmail', 'simple-icons:resend', 'simple-icons:sendgrid', 'simple-icons:mailgun', 'simple-icons:brevo', 'lucide:clipboard-paste', 'lucide:database', 'simple-icons:backblaze', 'simple-icons:minio', 'simple-icons:amazons3', 'simple-icons:wasabi', 'lucide:file-up', 'lucide:hash', 'simple-icons:telegram', 'simple-icons:slack', 'lucide:clapperboard', 'lucide:list-checks', 'lucide:audio-lines', 'lucide:captions', 'lucide:file-video', 'lucide:scissors', 'lucide:gauge', 'lucide:volume-x', 'lucide:map-pin-off', 'lucide:arrow-right-left', 'lucide:music', 'lucide:image-down', 'lucide:image-play', 'lucide:calendar-plus', 'lucide:radio-tower', 'lucide:smartphone', 'lucide:sliders-horizontal', ...templateIcons] } },
	// Build-time only: hashes the inline scripts into a CSP meta tag and adds SRI to each page.
	// The backend sends frame-ancestors, COOP and Permissions-Policy, which a meta tag can't carry.
	security: {
		enabled: process.env.NODE_ENV === 'production',
		strict: false,
		nonce: false,
		sri: true,
		removeLoggers: false,
		hidePoweredBy: false,
		rateLimiter: false,
		requestSizeLimiter: false,
		xssValidator: false,
		corsHandler: false,
		allowedMethodsRestricter: false,
		ssg: { meta: true, hashScripts: true, hashStyles: false, nitroHeaders: false, exportToPresets: false },
		headers: {
			contentSecurityPolicy: {
				'default-src': ['\'self\''],
				'script-src': ['\'self\''],
				'script-src-attr': ['\'none\''],
				'style-src': ['\'self\'', '\'unsafe-inline\''],
				'img-src': ['\'self\'', 'data:', 'blob:'],
				'media-src': ['\'self\'', 'blob:'],
				'font-src': ['\'self\'', 'data:'],
				'connect-src': ['\'self\''],
				'frame-src': ['\'none\''],
				'worker-src': ['\'self\''],
				'object-src': ['\'none\''],
				'base-uri': ['\'self\''],
				'form-action': ['\'self\''],
				'upgrade-insecure-requests': false,
			},
			crossOriginEmbedderPolicy: false,
			crossOriginOpenerPolicy: false,
			crossOriginResourcePolicy: false,
			originAgentCluster: false,
			permissionsPolicy: false,
			referrerPolicy: false,
			strictTransportSecurity: false,
			xContentTypeOptions: false,
			xDNSPrefetchControl: false,
			xDownloadOptions: false,
			xFrameOptions: false,
			xPermittedCrossDomainPolicies: false,
			xXSSProtection: false,
		},
	},
})
