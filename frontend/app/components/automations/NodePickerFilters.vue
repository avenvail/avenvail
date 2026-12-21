<template>
	<UPopover v-model:open="open" :content="{ align: 'end', side: 'bottom', sideOffset: 6, collisionPadding: 8 }" :ui="{ content: 'w-[min(18.5rem,calc(100vw-1rem))] max-h-[min(30rem,var(--reka-popover-content-available-height))] flex flex-col' }">
		<UButton
			color="neutral"
			variant="ghost"
			size="sm"
			icon="i-lucide-sliders-horizontal"
			trailing-icon="i-lucide-chevron-down"
			:class="count ? 'bg-elevated' : 'text-muted'"
			:aria-label="count ? t('automations.picker.filters.buttonActive', { n: count }) : t('automations.picker.filters.title')"
			data-testid="node-filters"
		>
			<span>{{ t('automations.picker.filters.title') }}</span>
			<UBadge v-if="count" :label="String(count)" size="sm" class="rounded-full min-w-5 justify-center tabular-nums" aria-hidden="true" data-testid="node-filters-count" />
		</UButton>

		<template #content>
			<div class="flex flex-col min-h-0" data-testid="node-filters-panel">
				<div class="flex items-center justify-between px-3 py-2">
					<p class="text-sm font-medium text-highlighted">
						{{ t('automations.picker.filters.title') }}
					</p>
					<UButton size="xs" color="neutral" variant="link" class="px-0" :disabled="!active" data-testid="node-filters-reset" @click="emit('reset')">
						{{ t('automations.picker.filters.resetAll') }}
					</UButton>
				</div>
				<USeparator />
				<div class="px-3 py-2.5">
					<p :id="`${id}-availability`" class="text-xs font-medium text-muted mb-2">
						{{ t('automations.picker.filters.availability') }}
					</p>
					<URadioGroup
						v-model="availability"
						:items="availabilityItems"
						:aria-labelledby="`${id}-availability`"
						:ui="{ fieldset: 'gap-y-1.5', label: 'font-normal' }"
						data-testid="node-filters-availability"
					/>
				</div>
				<template v-if="options.length">
					<USeparator />
					<div class="flex flex-col min-h-0 py-2.5">
						<p :id="`${id}-integrations`" class="px-3 text-xs font-medium text-muted mb-2">
							{{ t('automations.picker.filters.integration') }}
						</p>
						<div v-if="options.length > 6" class="px-3 mb-1.5">
							<UInput
								v-model="find"
								icon="i-lucide-search"
								size="sm"
								class="w-full"
								:placeholder="t('automations.picker.filters.searchIntegrations')"
								:aria-label="t('automations.picker.filters.searchIntegrations')"
								data-testid="node-filters-integration-search"
							/>
						</div>
						<div role="group" :aria-labelledby="`${id}-integrations`" class="min-h-0 overflow-y-auto px-1.5" data-testid="node-filters-integrations">
							<UCheckbox
								v-for="option in shown"
								:key="option.key"
								:model-value="integrations.includes(option.key)"
								class="rounded-md px-1.5 py-1 hover:bg-elevated/60"
								:ui="{ root: 'items-center', wrapper: 'ms-2 min-w-0', label: 'flex items-center gap-2 font-normal' }"
								:data-testid="`node-filter-${option.key}`"
								@update:model-value="toggle(option.key, $event === true)"
							>
								<template #label>
									<UIcon :name="option.logo" class="size-4 shrink-0 text-muted" aria-hidden="true" />
									<span class="truncate" :class="option.count ? 'text-default' : 'text-muted'">{{ option.name }}</span>
									<span class="ms-auto ps-2 text-xs text-dimmed tabular-nums" aria-hidden="true">{{ option.count }}</span>
									<span class="sr-only">{{ t('automations.picker.count', option.count) }}</span>
								</template>
							</UCheckbox>
							<p v-if="!shown.length" class="px-1.5 py-1 text-sm text-muted">
								{{ t('automations.picker.filters.noIntegrations') }}
							</p>
						</div>
					</div>
				</template>
			</div>
		</template>
	</UPopover>
</template>

<script setup lang="ts">
const props = defineProps<{ options: PickerIntegration[], count: number, active: boolean }>()
const availability = defineModel<AvailabilityFilter>('availability', { required: true })
const integrations = defineModel<string[]>('integrations', { required: true })
const emit = defineEmits<{ reset: [] }>()

const { t } = useI18n()
const id = useId()
const open = ref(false)
const find = ref('')

const availabilityItems = computed(() => [
	{ label: t('automations.picker.filters.allSteps'), value: 'all' },
	{ label: t('automations.picker.filters.ready'), value: 'ready' },
	{ label: t('automations.picker.filters.setup'), value: 'setup' },
])

/** Integrations with matching steps, plus the chosen ones even when another filter leaves them none. */
const shown = computed(() => {
	const query = normalizeText(find.value)
	return props.options.filter(o => (o.count > 0 || integrations.value.includes(o.key)) && (!query || normalizeText(o.name).includes(query)))
})

watch(open, (value) => {
	if (!value) find.value = ''
})

function toggle(key: string, on: boolean) {
	integrations.value = on ? [...integrations.value, key] : integrations.value.filter(k => k !== key)
}
</script>
