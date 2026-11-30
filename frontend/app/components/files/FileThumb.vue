<script setup lang="ts">
const props = defineProps<{ file: Pick<FileItem, 'id' | 'mimeType' | 'contentUrl' | 'thumbnailUrl'>, compact?: boolean }>()

const broken = ref(false)
const kind = computed(() => broken.value ? 'other' : props.file.thumbnailUrl ? 'image' : previewKind(props.file.mimeType))
const src = computed(() => props.file.thumbnailUrl ?? props.file.contentUrl)
watch(src, () => { broken.value = false })
const root = ref<HTMLElement>()
const snippet = ref<string | null>(null)
let observer: IntersectionObserver | undefined

async function loadSnippet() {
  const text = await textSnippet(props.file.id, props.file.contentUrl)
  snippet.value = text === null ? null : text.split(/\r?\n/).slice(0, 30).join('\n')
}

onMounted(() => {
  if (kind.value !== 'text' || !root.value) return
  observer = new IntersectionObserver((entries) => {
    if (!entries.some(e => e.isIntersecting)) return
    observer?.disconnect()
    loadSnippet()
  }, { rootMargin: '200px' })
  observer.observe(root.value)
})
onBeforeUnmount(() => observer?.disconnect())
</script>

<template>
  <div ref="root" class="absolute inset-0 grid place-items-center bg-elevated">
    <img v-if="kind === 'image'" :src="src" alt="" loading="lazy" @error="broken = true" class="absolute inset-0 size-full object-contain">
    <div
      v-else-if="kind === 'text' && snippet !== null"
      class="absolute inset-x-[12%] top-[10%] -bottom-px rounded-t-sm border border-b-0 border-default bg-default overflow-hidden mask-b-from-70%"
      aria-hidden="true"
      data-testid="text-thumb"
    >
      <pre
        class="m-0 font-mono [font-variant-ligatures:none] text-muted whitespace-pre-wrap break-words select-none"
        :class="compact ? 'p-1 text-[4px] leading-[6px]' : 'p-3 text-[8px] leading-[12px]'"
      >{{ snippet }}</pre>
    </div>
    <UIcon v-else :name="fileIcon(file.mimeType)" class="text-dimmed" :class="compact ? 'size-6' : 'size-10'" />
  </div>
</template>
