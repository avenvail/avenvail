export default defineNuxtConfig({
  compatibilityDate: '2026-11-01',
  modules: ['@nuxt/ui', '@nuxt/content'],
  css: ['@fontsource-variable/inter/wght.css', '@fontsource-variable/jetbrains-mono/wght.css', '~/assets/css/main.css'],
  devtools: { enabled: false },
  typescript: { strict: true },

  ui: { fonts: false },
  icon: { provider: 'none', clientBundle: { scan: { globInclude: ['**/*.{vue,ts,md,yml}'] } } },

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
      link: [{ rel: 'icon', type: 'image/svg+xml', href: '/favicon.svg' }],
    },
  },

  nitro: {
    preset: 'static',
    prerender: { routes: ['/'], crawlLinks: true },
  },
})
