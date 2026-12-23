<template>
	<div class="space-y-1" data-testid="connection-options">
		<USelectMenu
			:id="id"
			v-model="selected"
			:items="items"
			value-key="value"
			:multiple="multiple"
			:filter-fields="['label', 'description', 'value']"
			:create-item="{ position: 'bottom', when: 'always' }"
			:placeholder="placeholder"
			:disabled="disabled"
			:loading="status === 'pending'"
			:size="size"
			:clear="clearable && !multiple"
			:aria-describedby="describedby"
			class="w-full"
			@create="add"
		>
			<template #create-item-label="{ item }">
				{{ t('automations.connectionOptions.use', { value: item }) }}
			</template>
		</USelectMenu>
		<p v-if="!connectionId" class="text-meta text-muted">
			{{ t('automations.connectionOptions.chooseConnection') }}
		</p>
		<p v-else-if="error" class="text-meta text-warning">
			{{ t('automations.connectionOptions.unavailable') }}
		</p>
		<p v-else-if="warnUnlisted && status === 'success' && missing.length" class="text-meta text-warning" data-testid="connection-options-unlisted">
			{{ t('automations.connectionOptions.unlisted', { value: missing.join(', ') }) }}
		</p>
	</div>
</template>

<script setup lang="ts">
import type { SelectMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

const props = defineProps<{
	id?: string
	options: { list: string, connection: string, filterBy?: string | null, ignoreCase?: boolean }
	siblings: Record<string, unknown>
	multiple?: boolean
	placeholder?: string
	disabled?: boolean
	size?: 'xs' | 'sm' | 'md' | 'lg' | 'xl'
	max?: number
	clearable?: boolean
	describedby?: string
	/** Says when the connection doesn't list the value, such as a template's default. */
	warnUnlisted?: boolean
}>()
const model = defineModel<unknown>()
const { t } = useI18n()

const connectionId = computed(() => (props.siblings[props.options.connection] as { id?: string } | undefined)?.id)
const filter = computed(() => {
	const value = props.options.filterBy ? props.siblings[props.options.filterBy] : undefined
	return typeof value === 'string' && value ? value : undefined
})
const { data, status, error } = useAsyncData(
	() => `connection-options-${connectionId.value ?? 'none'}-${props.options.list}-${filter.value ?? ''}`,
	() => connectionId.value
		? Api.listConnectionOptions({ path: { id: connectionId.value, list: props.options.list }, query: { filter: filter.value } }).then(r => r.data.items)
		: Promise.resolve([]),
	{ watch: [connectionId, filter], server: false },
)

const values = computed<string[]>(() => {
	if (props.multiple) return Array.isArray(model.value) ? model.value.filter((v): v is string => typeof v === 'string') : []
	return typeof model.value === 'string' && model.value ? [model.value] : []
})
const selected = computed({
	get: () => props.multiple ? values.value : values.value[0],
	set: (v: string | string[] | undefined) => {
		if (Array.isArray(v)) {
			if (props.max && v.length > props.max && v.length > values.value.length) return
			model.value = v.length ? v : undefined
		}
		else model.value = v || undefined
	},
})

function add(value: string) {
	const text = value.trim()
	if (!text) return
	selected.value = props.multiple ? [...values.value.filter(v => v !== text), text] : text
}

const unlisted = computed(() => {
	const known = new Set((data.value ?? []).map(o => o.value))
	return values.value.filter(v => !known.has(v))
})
const missing = computed(() => {
	if (!props.options.ignoreCase) return unlisted.value
	const known = new Set((data.value ?? []).map(o => o.value.toLowerCase()))
	return unlisted.value.filter(v => !known.has(v.toLowerCase()))
})
const items = computed<SelectMenuItem[][]>(() => {
	const listed = data.value ?? []
	const groups = new Map<string, SelectMenuItem[]>()
	if (unlisted.value.length) groups.set('', unlisted.value.map(v => ({ label: v, value: v })))
	for (const option of listed) {
		const key = option.group ?? ''
		let group = groups.get(key)
		if (!group) {
			group = key ? [{ type: 'label', label: key }] : []
			groups.set(key, group)
		}
		group.push({ label: option.label, description: option.description ?? undefined, value: option.value })
	}
	return [...groups.values()]
})
</script>
