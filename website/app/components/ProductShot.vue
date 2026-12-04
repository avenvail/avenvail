<template>
	<picture>
		<template v-for="variant in variants" :key="variant.media">
			<template v-if="mode">
				<source type="image/avif" :media="variant.media" :srcset="srcset(variant, mode, 'avif')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
				<source type="image/webp" :media="variant.media" :srcset="srcset(variant, mode, 'webp')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
			</template>
			<template v-else>
				<source type="image/avif" :media="join(variant.media, '(prefers-color-scheme: dark)')" :srcset="srcset(variant, 'dark', 'avif')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
				<source type="image/webp" :media="join(variant.media, '(prefers-color-scheme: dark)')" :srcset="srcset(variant, 'dark', 'webp')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
				<source type="image/avif" :media="variant.media" :srcset="srcset(variant, 'light', 'avif')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
				<source type="image/webp" :media="variant.media" :srcset="srcset(variant, 'light', 'webp')" :sizes="variant.sizes" :width="variant.width" :height="variant.height">
			</template>
		</template>
		<img
			:src="`/screenshots/${name}-${mode ?? 'light'}.webp`"
			:alt="alt"
			:width="width"
			:height="height"
			:loading="eager ? 'eager' : 'lazy'"
			:fetchpriority="eager ? 'high' : undefined"
			decoding="async"
			class="block h-auto w-full"
		>
	</picture>
</template>

<script setup lang="ts">
interface Variant {
	name: string
	width: number
	height: number
	sizes?: string
	media?: string
}

const props = defineProps<{
	name: string
	alt: string
	width: number
	height: number
	sizes?: string
	eager?: boolean
	theme?: 'light' | 'dark'
	small?: { name: string, width: number, height: number }
}>()

const colorMode = useColorMode()
const mounted = ref(false)
onMounted(() => mounted.value = true)
const mode = computed(() => props.theme ?? (mounted.value && colorMode.preference !== 'system' ? colorMode.value as 'light' | 'dark' : null))

const variants = computed<Variant[]>(() => [
	...(props.small ? [{ ...props.small, sizes: '100vw', media: '(max-width: 639px)' }] : []),
	{ name: props.name, width: props.width, height: props.height, sizes: props.sizes },
])

function join(...queries: (string | undefined)[]) {
	return queries.filter(Boolean).join(' and ')
}

function srcset(variant: Variant, theme: string, format: string) {
	const file = `/screenshots/${variant.name}-${theme}`
	return `${file}.${format} ${variant.width}w, ${file}@2x.${format} ${variant.width * 2}w`
}
</script>
