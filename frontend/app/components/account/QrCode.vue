<script setup lang="ts">
import { encode } from 'uqr'

const props = defineProps<{ value: string, label: string }>()

const qr = computed(() => encode(props.value, { border: 2 }))
const path = computed(() => {
  let d = ''
  qr.value.data.forEach((row, y) => row.forEach((on, x) => {
    if (on) d += `M${x} ${y}h1v1h-1z`
  }))
  return d
})
</script>

<template>
  <svg :viewBox="`0 0 ${qr.size} ${qr.size}`" role="img" :aria-label="label" class="size-44 rounded-md bg-white" shape-rendering="crispEdges">
    <path :d="path" fill="black" />
  </svg>
</template>
