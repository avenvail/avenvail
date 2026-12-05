<template>
	<section class="space-y-1.5 text-sm" :aria-label="t('copies.label')" data-testid="file-copies">
		<p class="flex items-center gap-2 text-muted">
			<UIcon name="i-lucide-copy" class="size-4 shrink-0" />
			{{ t('copies.summary', copies.count) }}
		</p>
		<ul class="ps-6 space-y-1">
			<li v-for="f in copies.files" :key="f.id" class="flex items-baseline gap-2 min-w-0">
				<NuxtLink :to="fileLocation(f)" class="truncate text-default hover:text-highlighted hover:underline underline-offset-2" :title="f.name">
					{{ f.name }}
				</NuxtLink>
				<span class="shrink-0 text-meta text-muted tabular-nums">{{ formatDate(f.createdAt) }}</span>
			</li>
		</ul>
		<NuxtLink v-if="copies.count > copies.files.length" to="/duplicates" class="block ps-6 text-meta text-muted hover:text-highlighted">
			{{ t('copies.more', copies.count - copies.files.length) }}
		</NuxtLink>
	</section>
</template>

<script setup lang="ts">
import type * as Api from '~/api/generated'

defineProps<{ copies: Api.Copies }>()

const { t } = useI18n()
</script>
