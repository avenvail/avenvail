<template>
	<div
		:id="rowId"
		role="option"
		:aria-selected="active"
		:aria-disabled="!!entry.unavailable || undefined"
		class="group flex items-start gap-3 rounded-md px-3 select-none"
		:class="[
			compact ? 'min-h-12 py-2' : 'min-h-15 py-2.5',
			entry.unavailable ? 'cursor-not-allowed' : 'cursor-pointer',
			active ? 'bg-elevated' : entry.unavailable ? '' : 'hover:bg-elevated/60',
		]"
		:data-highlighted="active ? '' : undefined"
		:data-testid="`picker-node-${entry.node.id}`"
		@click="!entry.unavailable && emit('pick')"
		@mousemove="!active && emit('hover')"
	>
		<UIcon :name="entry.node.icon || 'i-lucide-puzzle'" class="shrink-0 mt-0.5" :class="[compact ? 'size-5' : 'size-5.5', entry.unavailable ? 'text-dimmed' : 'text-muted']" />
		<div class="min-w-0 flex-1">
			<div class="flex items-baseline gap-2 min-w-0">
				<span class="text-sm font-medium truncate" :class="entry.unavailable ? 'text-muted' : 'text-highlighted'">{{ entry.name }}</span>
				<span v-if="showCategory" class="text-xs text-dimmed truncate">{{ entry.categoryLabel }}</span>
			</div>
			<p v-if="entry.description" class="text-[13px] leading-snug text-muted" :class="compact ? 'line-clamp-1' : 'line-clamp-2'">
				{{ entry.description }}
			</p>
			<p v-if="entry.unavailable" class="mt-0.5 flex items-center gap-1 text-[13px] leading-snug text-muted">
				<UIcon name="i-lucide-ban" class="size-3.5 shrink-0" />
				{{ entry.reason }}
			</p>
			<template v-else-if="!compact">
				<p
					v-for="(need, i) in entry.needs"
					:key="i"
					class="mt-1 flex items-center gap-1.5 text-xs text-muted min-w-0"
					:title="t(connectionText[need.status], { capability: need.name })"
					:data-testid="`node-connection-${need.status}`"
				>
					<span class="size-1.5 rounded-full shrink-0" :class="dot[need.status]" aria-hidden="true" />
					<span class="truncate" aria-hidden="true">{{ need.name }}</span>
					<span v-if="need.status === 'missing'" class="shrink-0 text-warning" aria-hidden="true">· {{ t('automations.picker.setupRequired') }}</span>
					<span class="sr-only">{{ t(connectionText[need.status], { capability: need.name }) }}</span>
				</p>
				<p v-if="!entry.firstParty" class="mt-0.5 text-xs text-dimmed">
					{{ t('automations.providedBy', { plugin: entry.node.pluginId }) }}
				</p>
			</template>
		</div>
		<UIcon
			v-if="!entry.unavailable"
			name="i-lucide-plus"
			class="size-4 shrink-0 self-center text-muted"
			:class="active ? 'opacity-100' : 'opacity-0 group-hover:opacity-100'"
			aria-hidden="true"
		/>
	</div>
</template>

<script setup lang="ts">
defineProps<{ entry: PickerEntry, rowId: string, active: boolean, compact?: boolean, showCategory?: boolean }>()
const emit = defineEmits<{ pick: [], hover: [] }>()

const { t } = useI18n()

const dot: Record<ConnectionStatus, string> = { ready: 'bg-success', missing: 'bg-warning', unknown: 'bg-accented' }
const connectionText: Record<ConnectionStatus, string> = {
	ready: 'automations.picker.connectionReady',
	missing: 'automations.picker.connectionMissing',
	unknown: 'automations.picker.connectionUnknown',
}
</script>
