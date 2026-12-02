export default defineAppConfig({
  ui: {
    colors: {
      primary: 'iris',
      secondary: 'indigo',
      neutral: 'zinc',
      success: 'emerald',
      info: 'blue',
      warning: 'amber',
      error: 'red',
    },
    icons: {
      loading: 'i-lucide-loader-circle',
      search: 'i-lucide-search',
      menu: 'i-lucide-menu',
    },
    prose: {
      p: { base: 'my-6 leading-7 text-pretty' },
      ul: { base: 'list-disc ps-6 my-6 marker:text-(--ui-border-accented)' },
      ol: { base: 'list-decimal ps-6 my-6 marker:text-muted' },
      img: { slots: { base: 'rounded-md border border-default' } },
      callout: { slots: { base: 'max-w-(--docs-prose-width)' } },
    },
  },
  repository: 'https://github.com/BrOstro/tessra',
})
