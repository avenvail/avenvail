<template>
	<ul class="grid gap-3 grid-cols-2 sm:grid-cols-[repeat(auto-fill,220px)]" data-testid="folder-list" :aria-label="t('folders.listLabel')">
		<li
			v-for="folder in folders"
			:key="folder.id"
			class="group flex items-center min-w-0 rounded-lg border bg-muted transition-colors"
			:class="dropTarget === folder.id ? 'border-primary ring-1 ring-primary' : 'border-default hover:border-accented hover:bg-elevated/60'"
			draggable="true"
			@dragstart="emit('dragStart', $event, folder.id)"
			@dragend="emit('dragEnd')"
			@dragover="emit('dragOver', $event, folder.id)"
			@dragleave="emit('dragLeave')"
			@drop.prevent.stop="emit('drop', $event, folder.id)"
		>
			<NuxtLink :to="{ path: '/', query: { folder: folder.id } }" class="flex items-center gap-2 min-w-0 flex-1 px-3 py-2.5 rounded-s-lg focus-visible:outline-2 focus-visible:outline-primary">
				<UIcon name="i-lucide-folder" class="size-5 shrink-0 text-muted" />
				<span class="min-w-0">
					<span class="block truncate" :title="folder.name">{{ folder.name }}</span>
					<span class="block text-meta text-muted tabular-nums">{{ t('files.count', { n: folder.fileCount }, folder.fileCount) }}</span>
				</span>
			</NuxtLink>
			<UDropdownMenu :items="folderMenu(folder)" :content="{ align: 'end' }">
				<UButton
					icon="i-lucide-ellipsis" color="neutral" variant="ghost" size="sm"
					class="me-1 shrink-0 pointer-fine:opacity-0 pointer-fine:group-hover:opacity-100 pointer-fine:group-focus-within:opacity-100 pointer-fine:data-[state=open]:opacity-100"
					:aria-label="t('folders.actionsFor', { name: folder.name })"
				/>
			</UDropdownMenu>
		</li>
	</ul>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'

defineProps<{
	folders: Folder[]
	dropTarget: string | null
	folderMenu: (folder: Folder) => DropdownMenuItem[][]
}>()
const emit = defineEmits<{
	dragStart: [event: DragEvent, id: string]
	dragEnd: []
	dragOver: [event: DragEvent, id: string]
	dragLeave: []
	drop: [event: DragEvent, id: string]
}>()
const { t } = useI18n()
</script>
