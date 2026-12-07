<template>
	<img
		v-for="variant in variants"
		:key="variant.file"
		:src="`/workflows/${slug}/${variant.file}`"
		:width="variant.width"
		:height="variant.height"
		:alt="alt"
		decoding="async"
		class="h-auto"
		:class="[variant.class, wide ? 'max-w-none sm:max-w-full' : 'max-w-full']"
	>
</template>

<script setup lang="ts">
type Size = { width: number, height: number }
const props = defineProps<{ slug: string, file: string, sizes: Record<string, Size>, alt: string, wide?: boolean, scale?: number }>()

/** A 2x screenshot, and its -dark twin in dark mode when the example has one. */
const variants = computed(() => {
	const dark = props.file.replace(/(\.\w+)$/, '-dark$1')
	const half = (file: string) => {
		const size = props.sizes[file]
		return size ? { width: Math.round(size.width * (props.scale ?? 0.5)), height: Math.round(size.height * (props.scale ?? 0.5)) } : {}
	}
	if (!props.sizes[dark]) return [{ file: props.file, class: 'block', ...half(props.file) }]
	return [
		{ file: props.file, class: 'block dark:hidden', ...half(props.file) },
		{ file: dark, class: 'hidden dark:block', ...half(dark) },
	]
})
</script>
