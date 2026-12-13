<template>
	<div class="flex flex-col gap-1" data-testid="file-copies">
		<ul class="-mx-2 flex flex-col gap-1" :aria-label="t('copies.label')">
			<li v-for="f in copies.files" :key="f.id">
				<NuxtLink
					:to="fileLocation(f)"
					class="flex min-w-0 flex-col rounded-md px-2 py-1 hover:bg-elevated/60 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-primary"
					data-testid="file-copy"
				>
					<span class="truncate text-sm text-default" :title="f.name">{{ f.name }}</span>
					<span class="flex min-w-0 items-baseline gap-1 text-meta text-muted">
						<template v-if="location(f) !== null">
							<span class="truncate" :title="location(f)!" data-testid="file-copy-folder">{{ location(f) }}</span>
							<span aria-hidden="true">·</span>
						</template>
						<time class="shrink-0 tabular-nums" :datetime="f.createdAt" :title="formatDate(f.createdAt)">{{ day(f.createdAt) }}</time>
					</span>
				</NuxtLink>
			</li>
		</ul>
		<UButton to="/duplicates" size="xs" color="neutral" variant="link" trailing-icon="i-lucide-arrow-up-right" class="self-start px-0" data-testid="manage-duplicates">
			{{ t('copies.manage') }}
		</UButton>
	</div>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ copies: Api.Copies }>()

const { t } = useI18n()
const { path, ensure } = useFolders()
onMounted(() => { ensure().catch(() => {}) })

function location(f: Api.CopyItem): string | null {
	if (!f.folderId) return t('fileDetail.rootFolder')
	const folders = path(f.folderId)
	return folders.length ? folders.map(p => p.name).join(' / ') : null
}

function day(iso: string) {
	return new Date(iso).toLocaleDateString(formatLocale(), { dateStyle: 'medium' })
}
</script>
