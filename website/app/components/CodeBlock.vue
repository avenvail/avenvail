<template>
	<div class="overflow-hidden rounded-lg border border-(--ui-border-accented) bg-default">
		<div class="flex items-center justify-between border-b border-default bg-elevated/60 py-1.5 ps-4 pe-1.5">
			<span class="font-mono text-[0.8125rem] text-toned">{{ filename }}</span>
			<UButton :icon="copied ? 'i-lucide-check' : 'i-lucide-copy'" :label="copied ? 'Copied' : 'Copy'" :aria-label="copied ? 'Copied' : `Copy ${filename}`" color="neutral" variant="ghost" size="sm" @click="copy" />
		</div>
		<pre class="overflow-x-auto p-4 font-mono text-sm leading-relaxed text-highlighted"><code>{{ code }}</code></pre>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ filename: string, code: string }>()

const copied = ref(false)
async function copy() {
	try {
		await navigator.clipboard.writeText(props.code)
	}
	catch {
		const area = document.createElement('textarea')
		area.value = props.code
		document.body.append(area)
		area.select()
		document.execCommand('copy')
		area.remove()
	}
	copied.value = true
	setTimeout(() => copied.value = false, 1500)
}
</script>
