<script setup lang="ts">
import type { ContentNavigationItem } from '@nuxt/content'
import type { BreadcrumbItem } from '@nuxt/ui'
import { findPageBreadcrumb } from '@nuxt/content/utils'

definePageMeta({ layout: 'docs' })

const route = useRoute()
const navigation = inject<Ref<ContentNavigationItem[] | undefined>>('navigation')
const path = computed(() => route.path.replace(/\/$/, '') || '/')

const { data: page } = await useAsyncData(path.value, () => queryCollection('docs').path(path.value).first())
if (!page.value) throw createError({ statusCode: 404, statusMessage: 'Page not found', fatal: true })

const { data: surround } = await useAsyncData(`${path.value}-surround`, () =>
  queryCollectionItemSurroundings('docs', path.value, { fields: ['description'] }))

useSeoMeta({ title: page.value.title, description: page.value.description })

const breadcrumb = computed<BreadcrumbItem[]>(() => {
  const trail = findPageBreadcrumb(navigation?.value, page.value?.path, { indexAsChild: true })
    .filter(item => item.path !== page.value?.path)
    .map(item => ({ label: item.title, to: item.page === false ? undefined : item.path }))
  const current = (page.value?.navigation as { title?: string } | undefined)?.title ?? page.value?.title
  return trail.length ? [...trail, { label: current }] : []
})

const toc = computed(() => page.value?.body?.toc?.links ?? [])
const hasToc = computed(() => toc.value.length > 1)
</script>

<template>
  <div v-if="page" class="lg:grid" :class="hasToc ? 'lg:grid-cols-[minmax(0,1fr)_var(--docs-toc-width)]' : ''">
    <article class="min-w-0 px-4 sm:px-6 lg:px-8 2xl:px-12 pb-16">
      <div class="mx-auto max-w-(--docs-article-width)">
        <DocsTocMobile v-if="hasToc" :links="toc" class="lg:hidden" />

        <header class="pt-8 lg:pt-10 pb-8 border-b border-default">
          <UBreadcrumb v-if="breadcrumb.length" :items="breadcrumb" class="mb-3" :ui="{ link: 'text-sm', item: 'min-w-0' }" />
          <h1 class="text-3xl sm:text-4xl/tight font-bold text-highlighted text-pretty">
            {{ page.title }}
          </h1>
          <p v-if="page.description" class="mt-3 text-lg text-muted text-pretty max-w-(--docs-prose-width)">
            {{ page.description }}
          </p>
        </header>

        <ContentRenderer :value="page" class="docs-prose pt-2" />

        <footer class="mt-16 space-y-8">
          <DocsSurround v-if="surround?.some(Boolean)" :surround="surround" />
          <div class="border-t border-default pt-6" :class="hasToc ? 'lg:hidden' : ''">
            <DocsPageActions :stem="page.stem" :extension="page.extension" :title="page.title" />
          </div>
        </footer>
      </div>
    </article>

    <aside v-if="hasToc" data-toc-scroll class="hidden lg:block sticky top-(--ui-header-height) h-[calc(100dvh-var(--ui-header-height))] overflow-y-auto overscroll-contain py-10 pe-4 xl:pe-6">
      <DocsToc :links="toc" />
      <USeparator class="my-6" />
      <DocsPageActions :stem="page.stem" :extension="page.extension" :title="page.title" />
    </aside>
  </div>
</template>
