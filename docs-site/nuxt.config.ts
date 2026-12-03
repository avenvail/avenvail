import { redirects } from './redirects'

export default defineNuxtConfig({
  compatibilityDate: '2026-11-01',
  modules: ['@nuxt/ui', '@nuxt/content'],
  css: ['@fontsource-variable/inter/wght.css', '@fontsource-variable/jetbrains-mono/wght.css', '~/assets/css/main.css'],
  devtools: { enabled: false },
  typescript: { strict: true },

  ui: { fonts: false },
  icon: {
    provider: 'none',
    clientBundle: {
      scan: { globInclude: ['**/*.{vue,ts,md,yml}'] },
      icons: ['lucide:rocket', 'lucide:folder', 'lucide:workflow', 'lucide:plug', 'lucide:sparkles', 'lucide:server', 'lucide:book-open', 'lucide:library', 'lucide:scale', 'lucide:braces'],
    },
  },

  content: {
    build: {
      markdown: {
        toc: { depth: 3, searchDepth: 2 },
        highlight: { theme: { default: 'github-light', dark: 'github-dark' }, langs: ['json', 'bash', 'yaml'] },
      },
    },
    experimental: { sqliteConnector: 'native' },
  },

  app: {
    head: {
      htmlAttrs: { lang: 'en' },
      link: [
        { rel: 'icon', href: '/favicon.ico', sizes: '48x48' },
        { rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' },
        { rel: 'apple-touch-icon', href: '/apple-touch-icon.png' },
      ],
    },
  },

  routeRules: Object.fromEntries(Object.entries(redirects).map(([from, to]) => [from, { redirect: { to, statusCode: 301 } }])),

  nitro: {
    preset: 'static',
    prerender: { routes: ['/', '/api', '/_redirects', ...Object.keys(redirects)], crawlLinks: true },
  },
})
