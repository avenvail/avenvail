<template>
	<li :data-testid="testid">
		<div class="flex flex-col gap-3 px-4 py-3.5 sm:flex-row sm:items-center sm:gap-4">
			<div class="flex min-w-0 flex-1 items-start gap-3">
				<UIcon :name="icon" class="size-5 shrink-0 text-muted mt-0.5" />
				<div class="min-w-0">
					<p class="font-medium text-highlighted">
						{{ title }}
					</p>
					<p class="text-meta text-muted text-pretty">
						{{ description }}
					</p>
				</div>
			</div>
			<div class="flex shrink-0 flex-wrap items-center gap-3 pl-8 sm:pl-0">
				<UBadge v-if="status" :color="statusColor ?? 'neutral'" variant="subtle" size="md">
					{{ status }}
				</UBadge>
				<slot name="actions" />
			</div>
		</div>
		<slot />
	</li>
</template>

<script setup lang="ts">
import type { BadgeProps } from '@nuxt/ui'

defineProps<{ icon: string, title: string, description: string, status?: string, statusColor?: BadgeProps['color'], testid?: string }>()
</script>
