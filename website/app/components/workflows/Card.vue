<template>
	<article class="group relative flex flex-col gap-4 rounded-xl border p-5 transition-colors" :class="featured ? 'border-primary/30 bg-primary/4 shadow-sm hover:border-primary/60' : 'border-default bg-default hover:border-(--ui-border-accented) hover:bg-elevated/40'">
		<div class="flex items-start gap-3">
			<span class="flex size-9 shrink-0 items-center justify-center rounded-lg bg-primary/10 text-primary">
				<UIcon :name="`i-lucide-${page.icon}`" class="size-5" />
			</span>
			<h3 class="text-base leading-snug font-semibold text-highlighted">
				<NuxtLink :to="`/workflows/${page.slug}`" class="after:absolute after:inset-0 after:rounded-xl focus-visible:outline-none group-has-focus-visible:underline">
					{{ page.title }}
				</NuxtLink>
			</h3>
		</div>
		<p class="line-clamp-3 text-sm leading-relaxed text-toned">
			{{ page.summary }}
		</p>
		<WorkflowsBadges :page="page" small class="mt-auto" />
	</article>
</template>

<script setup lang="ts">
import type { WorkflowPage } from '../../../workflows/library'

defineProps<{ page: WorkflowPage, featured?: boolean }>()
</script>
