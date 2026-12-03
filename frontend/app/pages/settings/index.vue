<script setup lang="ts">
definePageMeta({
  redirect: (to) => {
    const tab = to.query.tab
    return { path: `/settings/${tab === 'password' ? 'security' : typeof tab === 'string' && ['sharex', 'storage', 'security'].includes(tab) ? tab : 'tokens'}`, query: {} }
  },
})
</script>

<template>
  <div />
</template>
