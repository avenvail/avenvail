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
      codeIcon: {
        'md': 'i-lucide-file-text',
        'yaml': 'i-lucide-file-code',
        'yml': 'i-lucide-file-code',
        'json': 'i-lucide-file-code',
        'ts': 'i-lucide-file-code',
        'cs': 'i-lucide-file-code',
        'env': 'i-lucide-file-cog',
        '.env': 'i-lucide-file-cog',
        'bash': 'i-lucide-terminal',
        'sh': 'i-lucide-terminal',
      },
    },
  },
  repository: 'https://github.com/avenvail/avenvail',
})
