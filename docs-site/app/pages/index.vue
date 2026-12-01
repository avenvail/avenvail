<script setup lang="ts">
const { data: page } = await useAsyncData('landing', () => queryCollection('landing').path('/').first())
if (!page.value) throw createError({ statusCode: 404, statusMessage: 'Page not found', fatal: true })

useSeoMeta({ title: page.value.title, description: page.value.description })
</script>

<template>
  <ContentRenderer v-if="page" :value="page" :prose="false" />
</template>
