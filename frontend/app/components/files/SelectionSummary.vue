<script setup lang="ts">
const props = defineProps<{ files: FileItem[], count: number }>()
const emit = defineEmits<{ close: [], remove: [id: string] }>()

const { t } = useI18n()
const listLimit = 50
const totalSize = computed(() => props.files.reduce((sum, f) => sum + f.size, 0))
const shared = computed(() => props.files.filter(f => f.shareUrl).length)
const thumbs = computed(() => props.files.slice(0, 4))
const extra = computed(() => props.count - thumbs.value.length)
const listed = computed(() => props.files.slice(0, listLimit))
</script>

<template>
  <div class="flex flex-col min-h-full" data-testid="selection-summary">
    <header class="sticky top-0 z-10 flex items-center gap-1 h-(--ui-header-height) shrink-0 px-4 border-b border-default bg-default">
      <h2 class="flex-1 min-w-0 truncate font-semibold text-highlighted">
        {{ t('bulk.summaryTitle') }}
      </h2>
      <UButton icon="i-lucide-x" color="neutral" variant="ghost" size="sm" :aria-label="t('files.closeDetails')" @click="emit('close')" />
    </header>
    <div class="p-4 flex flex-col gap-4">
      <ul class="grid grid-cols-5 gap-2" :aria-label="t('bulk.summaryTitle')">
        <li v-for="f in thumbs" :key="f.id" class="relative aspect-square rounded-md border border-default overflow-hidden">
          <FilesFileThumb :file="f" compact />
        </li>
        <li
          v-if="extra > 0"
          class="aspect-square rounded-md border border-default bg-elevated grid place-items-center text-sm font-medium text-muted tabular-nums"
          data-testid="summary-extra"
        >
          +{{ extra }}
        </li>
      </ul>
      <dl class="grid grid-cols-[6rem_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm tabular-nums items-baseline">
        <dt class="text-muted">
          {{ t('bulk.totalSize') }}
        </dt>
        <dd>{{ formatBytes(totalSize) }}</dd>
        <dt class="text-muted">
          {{ t('bulk.sharing') }}
        </dt>
        <dd data-testid="summary-shared">
          {{ t('bulk.sharedOf', { n: shared, total: files.length }, files.length) }}
        </dd>
      </dl>
      <USeparator />
      <ul class="flex flex-col -mx-2" data-testid="summary-files">
        <li v-for="f in listed" :key="f.id" class="group flex items-center gap-2 min-w-0 h-8 px-2 rounded-md hover:bg-elevated">
          <UIcon :name="fileIcon(f.mimeType)" class="size-4 shrink-0 text-muted" />
          <UTooltip :text="f.name" :content="{ align: 'start' }" class="flex-1 min-w-0">
            <span class="flex-1 min-w-0 truncate text-sm">{{ f.name }}</span>
          </UTooltip>
          <UButton
            icon="i-lucide-x" size="xs" color="neutral" variant="ghost"
            class="shrink-0 pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 focus-visible:opacity-100"
            :aria-label="t('bulk.deselect', { name: f.name })"
            @click="emit('remove', f.id)"
          />
        </li>
        <li v-if="count > listed.length" class="px-2 text-meta text-muted ps-8">
          {{ t('bulk.andMore', { n: count - listed.length }) }}
        </li>
      </ul>
    </div>
  </div>
</template>
