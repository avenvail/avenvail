<script setup lang="ts">
const { data: page } = await useAsyncData('landing', () => queryCollection('landing').path('/').first())
if (!page.value) throw createError({ statusCode: 404, statusMessage: 'Page not found', fatal: true })

const { repository } = useAppConfig()

useSeoMeta({ title: page.value.title, description: page.value.description })
</script>

<template>
  <div v-if="page" class="mx-auto w-full max-w-[84rem] px-4 sm:px-6 lg:px-8 pb-20">
    <section class="pt-10 pb-10 sm:pt-14 border-b border-default">
      <h1 class="text-3xl sm:text-4xl/tight font-bold text-highlighted">
        {{ page.title }}
      </h1>
      <p class="mt-3 max-w-2xl text-lg text-muted text-pretty">
        {{ page.description }}
      </p>
      <div class="mt-6 flex flex-wrap gap-2">
        <UButton to="/getting-started" size="lg" trailing-icon="i-lucide-arrow-right">
          Get started
        </UButton>
        <UButton :to="repository" target="_blank" size="lg" color="neutral" variant="outline" icon="i-simple-icons-github">
          View on GitHub
        </UButton>
      </div>
    </section>

    <section class="pt-10" aria-labelledby="start-title">
      <h2 id="start-title" class="text-xl font-semibold text-highlighted mb-4">
        {{ page.start.title }}
      </h2>
      <div class="grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
        <HomeCard v-for="item in page.start.items" :key="item.to" v-bind="item" />
      </div>
    </section>

    <section class="pt-12" aria-labelledby="explore-title">
      <h2 id="explore-title" class="text-xl font-semibold text-highlighted mb-4">
        {{ page.explore.title }}
      </h2>
      <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
        <HomeCard v-for="item in page.explore.items" :key="item.to" v-bind="item" compact />
      </div>
    </section>

    <div class="pt-12 grid gap-12 lg:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]">
      <section aria-labelledby="guides-title">
        <h2 id="guides-title" class="text-xl font-semibold text-highlighted mb-4">
          {{ page.guides.title }}
        </h2>
        <ul class="divide-y divide-default rounded-md border border-default">
          <li v-for="item in page.guides.items" :key="item.to">
            <ULink :to="item.to" class="group flex items-center gap-4 px-4 py-3 hover:bg-elevated/50 transition-colors focus-visible:outline-2 focus-visible:outline-primary rounded-md">
              <span class="min-w-0 flex-1">
                <span class="block font-medium text-highlighted group-hover:text-primary transition-colors">{{ item.title }}</span>
                <span class="block text-sm text-muted">{{ item.description }}</span>
              </span>
              <UIcon name="i-lucide-arrow-right" class="size-4 shrink-0 text-dimmed group-hover:text-primary" />
            </ULink>
          </li>
        </ul>
      </section>

      <section aria-labelledby="community-title">
        <h2 id="community-title" class="text-xl font-semibold text-highlighted mb-4">
          {{ page.community.title }}
        </h2>
        <ul class="space-y-1">
          <li v-for="item in page.community.items" :key="item.label">
            <ULink :to="item.to" :target="item.to.startsWith('http') ? '_blank' : undefined" class="inline-flex items-center gap-2 py-1 text-sm text-muted hover:text-highlighted rounded-sm focus-visible:outline-2 focus-visible:outline-primary">
              <UIcon :name="item.icon" class="size-4 shrink-0" />
              {{ item.label }}<span v-if="item.to.startsWith('http')" class="sr-only"> (opens in a new tab)</span>
            </ULink>
          </li>
        </ul>
      </section>
    </div>
  </div>
</template>
