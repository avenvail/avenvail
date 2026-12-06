<template>
	<UEmpty
		v-if="filtered"
		icon="i-lucide-search-x"
		:title="t('files.noMatches')"
		:actions="[
			{ label: t('files.clearFilters'), color: 'neutral', variant: 'outline', onClick: () => emit('clearFilters') },
			...(folderId && !includeSubfolders ? [{ label: t('files.searchSubfolders'), color: 'neutral' as const, variant: 'ghost' as const, onClick: () => emit('searchSubfolders') }] : []),
		]"
		class="py-16"
		data-testid="no-matches"
	/>
	<UEmpty
		v-else-if="folderId"
		icon="i-lucide-folder-open"
		:title="t('folders.emptyTitle')"
		:description="t('folders.emptyDescription')"
		:actions="[
			{ label: t('files.chooseFiles'), icon: 'i-lucide-upload', onClick: () => emit('upload') },
			{ label: t('folders.new'), icon: 'i-lucide-folder-plus', color: 'neutral', variant: 'outline', onClick: () => emit('newFolder', folderId!) },
		]"
		class="py-16"
		data-testid="folder-empty"
	/>
	<UEmpty
		v-else
		icon="i-lucide-files"
		:title="t('files.emptyTitle')"
		:description="t('files.emptyDescription')"
		:actions="[
			{ label: t('files.chooseFiles'), icon: 'i-lucide-upload', onClick: () => emit('upload') },
			{ label: t('files.emptyLink'), icon: 'i-lucide-camera', color: 'neutral', variant: 'outline', to: '/settings/clients' },
		]"
		class="py-16"
	/>
</template>

<script setup lang="ts">
defineProps<{ filtered: boolean, folderId: string | null, includeSubfolders: boolean }>()
const emit = defineEmits<{ clearFilters: [], searchSubfolders: [], upload: [], newFolder: [parentId: string] }>()
const { t } = useI18n()
</script>
