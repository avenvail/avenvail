<script setup lang="ts">
import type { ContentNavigationItem } from '@nuxt/content'
import { findPageHeadline } from '@nuxt/content/utils'

definePageMeta({ layout: 'docs' })

const route = useRoute()
const { repository } = useAppConfig()
const navigation = inject<Ref<ContentNavigationItem[] | undefined>>('navigation')
const path = computed(() => route.path.replace(/\/$/, '') || '/')

const { data: page } = await useAsyncData(path.value, () => queryCollection('docs').path(path.value).first())
if (!page.value) throw createError({ statusCode: 404, statusMessage: 'Page not found', fatal: true })

const { data: surround } = await useAsyncData(`${path.value}-surround`, () =>
  queryCollectionItemSurroundings('docs', path.value, { fields: ['description'] }))

useSeoMeta({ title: page.value.title, description: page.value.description })

const headline = computed(() => findPageHeadline(navigation?.value, page.value?.path))
const editLink = computed(() => `${repository}/edit/main/docs-site/content/${page.value?.stem}.${page.value?.extension}`)
</script>

<template>
  <UPage v-if="page">
    <UPageHeader :title="page.title" :description="page.description" :headline="headline" />

    <UPageBody>
      <ContentRenderer :value="page" />
      <USeparator v-if="surround?.length" />
      <UContentSurround :surround="surround" />
    </UPageBody>

    <template v-if="page.body?.toc?.links?.length" #right>
      <UContentToc title="On this page" :links="page.body.toc.links">
        <template #bottom>
          <div class="hidden lg:block space-y-6 mt-6">
            <USeparator type="dashed" />
            <UPageLinks :links="[{ icon: 'i-lucide-pencil', label: 'Edit this page', to: editLink, target: '_blank' }]" />
          </div>
        </template>
      </UContentToc>
    </template>
  </UPage>
</template>
