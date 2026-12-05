<template>
	<li class="flex flex-col gap-2 p-3 rounded-lg border border-default bg-default" :data-state="state" data-testid="share-card">
		<div class="flex items-center gap-2 min-w-0">
			<UIcon :name="share.hasPassword ? 'i-lucide-lock' : 'i-lucide-link'" class="size-4 shrink-0" :class="state === 'active' ? 'text-default' : 'text-dimmed'" />
			<span class="min-w-0 flex-1 truncate text-sm font-medium" :class="state === 'active' ? 'text-highlighted' : 'text-muted'">
				{{ share.name ?? t(share.hasPassword ? 'fileDetail.protectedLink' : 'fileDetail.publicLink') }}
			</span>
			<UBadge v-if="state !== 'active'" size="sm" variant="subtle" :color="shareStatus[state].color" :icon="shareStatus[state].icon">
				{{ t(`common.status.${state}`) }}
			</UBadge>
			<UDropdownMenu v-if="actions.length" :items="actions" :content="{ align: 'end' }">
				<UButton icon="i-lucide-ellipsis" size="xs" color="neutral" variant="ghost" class="-my-1 -me-1" :aria-label="t('fileDetail.linkActions')" />
			</UDropdownMenu>
		</div>

		<div class="flex items-center gap-1 min-w-0 rounded-md bg-elevated ps-2.5 pe-0.5 h-8">
			<code class="min-w-0 flex-1 truncate text-code" :class="state === 'active' ? 'text-default' : 'text-dimmed line-through'" :title="share.url">{{ share.url }}</code>
			<UButton v-if="share.active" icon="i-lucide-copy" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.copyLink')" @click="emit('copy')" />
		</div>

		<ul class="flex flex-wrap items-center gap-x-3 gap-y-1 text-meta text-muted tabular-nums" :aria-label="t('fileDetail.linkDetails')">
			<li class="inline-flex items-center gap-1" :title="fullDate">
				<UIcon :name="share.revokedAt ? 'i-lucide-ban' : 'i-lucide-clock'" class="size-3.5 shrink-0" />
				<span>{{ expiry }}</span>
			</li>
			<li class="inline-flex items-center gap-1">
				<UIcon name="i-lucide-eye" class="size-3.5 shrink-0" />
				<span>{{ counts.views }}</span>
			</li>
			<li class="inline-flex items-center gap-1">
				<UIcon name="i-lucide-download" class="size-3.5 shrink-0" />
				<span>{{ counts.downloads }}</span>
			</li>
		</ul>
	</li>
</template>

<script setup lang="ts">
const props = defineProps<{ share: Share }>()
const emit = defineEmits<{ copy: [], edit: [], revoke: [] }>()

const { t } = useI18n()
const shareCounts = useShareCounts()

const state = computed(() => shareState(props.share))
const counts = computed(() => shareCounts(props.share))

const expiry = computed(() => {
	const s = props.share
	if (s.revokedAt) return t('fileDetail.revokedOn', { date: formatCompactDate(s.revokedAt) })
	if (s.expiresAt) return t(Date.parse(s.expiresAt) > Date.now() ? 'fileDetail.expiresOn' : 'fileDetail.expiredOn', { date: formatCompactDate(s.expiresAt) })
	return t('fileDetail.expiry.never')
})

const fullDate = computed(() => {
	const at = props.share.revokedAt ?? props.share.expiresAt
	return at ? formatDate(at) : undefined
})

const actions = computed(() => {
	const s = props.share
	if (s.revokedAt) return []
	return [
		[
			...(s.active ? [{ label: t('fileDetail.openLink'), icon: 'i-lucide-external-link', to: s.url, target: '_blank', external: true }] : []),
			{ label: t('sharing.settingsTitle'), icon: 'i-lucide-settings-2', onSelect: () => emit('edit') },
		],
		[
			{ label: t('fileDetail.revokeLink'), icon: 'i-lucide-ban', color: 'error' as const, onSelect: () => emit('revoke') },
		],
	]
})
</script>
