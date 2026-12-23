<template>
	<UAlert v-if="loadError" color="error" variant="subtle" :title="t('automations.templates.setupLoadError')" :description="problemMessage(loadError)" data-testid="template-setup-error" />
	<div v-else class="space-y-6" data-testid="template-setup">
		<section class="space-y-3">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.templates.sections.general') }}
			</h3>
			<UFormField :label="t('automations.templates.name')" name="name" required :error="showErrors && !name.trim() ? t('automations.templates.inputProblems.required') : undefined">
				<UInput v-model="name" maxlength="100" class="w-full" data-testid="template-name" />
			</UFormField>
		</section>

		<section v-if="connectionResources.length" class="space-y-3" data-testid="template-connections">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.templates.sections.connections') }}
			</h3>
			<UFormField
				v-for="resource in connectionResources"
				:key="resource.key"
				:label="resource.name"
				:description="resource.description ?? undefined"
				:help="connectionHelp(resource)"
				:required="resource.required"
				:name="resource.key"
			>
				<ConnectionsConnectionSelect
					v-if="resource.capability"
					v-model="choices[resource.key]"
					:capability="resource.capability"
					:version="resource.capabilityVersion ?? 1"
					:features="resource.features ?? []"
					:disabled="disabled"
					:data-testid="`template-resource-${resource.key}`"
				/>
				<p v-else class="text-sm text-muted">
					{{ t('automations.templates.connectionUnavailable') }}
				</p>
				<p v-if="resource.capability && !choices[resource.key] && !mustChoose(resource)" class="text-meta text-muted mt-1.5" :data-testid="`template-later-${resource.key}`">
					{{ t('automations.templates.chooseLater') }}
				</p>
			</UFormField>
		</section>

		<section v-if="template.inputs.length" class="space-y-3" data-testid="template-inputs">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.templates.sections.options') }}
			</h3>
			<UFormField
				v-for="input in template.inputs"
				:key="input.key"
				:label="input.name"
				:description="input.description ?? undefined"
				:required="input.required"
				:error="inputError(input)"
				:name="`input-${input.key}`"
			>
				<USwitch
					v-if="input.type === 'boolean'"
					:model-value="!!inputs[input.key]"
					:disabled="disabled"
					:data-testid="`template-input-${input.key}`"
					@update:model-value="inputs[input.key] = $event"
				/>
				<USelect
					v-else-if="input.type === 'choice'"
					v-model="inputs[input.key] as string"
					:items="(input.options ?? []).map(o => ({ value: o.value, label: o.label }))"
					:disabled="disabled"
					class="w-full"
					:data-testid="`template-input-${input.key}`"
				/>
				<UInputNumber
					v-else-if="input.type === 'number'"
					:model-value="typeof inputs[input.key] === 'number' ? inputs[input.key] as number : null"
					:min="input.min ?? undefined"
					:max="input.max ?? undefined"
					:step="input.integer ? 1 : 0.1"
					:disabled="disabled"
					class="w-40"
					:data-testid="`template-input-${input.key}`"
					@update:model-value="inputs[input.key] = $event ?? null"
				/>
				<AutomationsFieldsConnectionOptions
					v-else-if="input.suggestions"
					:model-value="inputs[input.key]"
					:options="{ list: input.suggestions.list, connection: 'connection', filterBy: 'filter', ignoreCase: input.suggestions.ignoreCase }"
					:siblings="suggestionSource(input.suggestions)"
					:disabled="disabled"
					:clearable="!input.required"
					:placeholder="t('automations.templates.chooseOrType')"
					warn-unlisted
					:data-testid="`template-input-${input.key}`"
					@update:model-value="inputs[input.key] = ($event as string | undefined) ?? null"
				/>
				<UInput
					v-else
					:model-value="(inputs[input.key] as string | null) ?? ''"
					:maxlength="input.maxLength ?? 2000"
					:disabled="disabled"
					class="w-full"
					:data-testid="`template-input-${input.key}`"
					@update:model-value="inputs[input.key] = String($event)"
				/>
			</UFormField>
		</section>

		<section v-if="fieldResources.length" class="space-y-3" data-testid="template-fields">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.templates.sections.fields') }}
			</h3>
			<div class="border border-default rounded-lg overflow-x-auto">
				<table class="w-full text-sm">
					<thead class="text-muted text-meta bg-muted">
						<tr class="border-b border-default">
							<th class="text-start font-medium px-3 py-2">
								{{ t('automations.templates.fieldsTable.field') }}
							</th>
							<th class="text-start font-medium px-3 py-2">
								{{ t('automations.templates.fieldsTable.type') }}
							</th>
							<th class="text-start font-medium px-3 py-2 w-1/2">
								{{ t('automations.templates.fieldsTable.destination') }}
							</th>
						</tr>
					</thead>
					<tbody class="divide-y divide-default">
						<tr v-for="resource in fieldResources" :key="resource.key" :data-testid="`template-field-${resource.key}`">
							<td class="px-3 py-2 text-highlighted">
								{{ resource.name }}
								<p v-if="choices[resource.key] === TEMPLATE_CREATE && fieldCollision(resource, fields.fields.value)" class="text-meta text-muted font-normal" :data-testid="`template-field-collision-${resource.key}`">
									{{ t('automations.templates.fieldCollision', { name: fieldCollision(resource, fields.fields.value)!.label }) }}
								</p>
							</td>
							<td class="px-3 py-2 text-muted">
								{{ fieldTypeName(resource.fieldType) }}
							</td>
							<td class="px-3 py-1.5">
								<USelectMenu
									v-model="choices[resource.key]"
									:items="options(resource)"
									value-key="value"
									size="sm"
									class="w-full"
									:disabled="disabled"
									:aria-label="t('automations.templates.fieldsTable.destinationFor', { name: resource.name, value: options(resource).find(o => o.value === choices[resource.key])?.label ?? '' })"
									:data-testid="`template-resource-${resource.key}`"
								/>
							</td>
						</tr>
					</tbody>
				</table>
			</div>
		</section>

		<section v-if="otherResources.length" class="space-y-3" data-testid="template-resources">
			<h3 class="text-sm font-semibold text-highlighted">
				{{ t('automations.templates.sections.resources') }}
			</h3>
			<UFormField
				v-for="resource in otherResources"
				:key="resource.key"
				:label="resource.name"
				:description="resource.description ?? undefined"
				:help="mustChoose(resource) ? t('automations.templates.triggerNeeds') : undefined"
				:required="resource.required"
				:name="resource.key"
			>
				<USelectMenu
					v-model="choices[resource.key]"
					:items="options(resource)"
					value-key="value"
					class="w-full"
					:disabled="disabled"
					:data-testid="`template-resource-${resource.key}`"
				/>
			</UFormField>
		</section>
	</div>
</template>

<script setup lang="ts">
const props = defineProps<{ template: TemplateItem, disabled?: boolean, showErrors?: boolean }>()
const choices = defineModel<Record<string, string | undefined>>('choices', { required: true })
const inputs = defineModel<Record<string, TemplateInputValue>>('inputs', { required: true })
const name = defineModel<string>('name', { required: true })

const { t } = useI18n()
const connections = useConnections()
const folders = useFolders()
const tags = useTags()
const fields = useFields()

const emit = defineEmits<{ ready: [ready: boolean] }>()
const loadError = ref<unknown>(null)

try {
	await Promise.all([
		connections.ensure(),
		folders.ensure(),
		tags.ensure(),
		fields.ensure(),
	])
}
catch (e) {
	loadError.value = e
}

const connectionResources = computed(() => props.template.resources.filter(r => r.type === 'connection'))
const fieldResources = computed(() => props.template.resources.filter(r => r.type === 'field'))
const otherResources = computed(() => props.template.resources.filter(r => r.type === 'folder' || r.type === 'tag'))

function existing(resource: TemplateResource) {
	const resourceName = resource.name.toLowerCase()
	switch (resource.type) {
		case 'folder': return folders.folders.value.filter(f => f.parentId === null).find(f => f.name.toLowerCase() === resourceName)?.id
		case 'tag': return tags.tags.value.find(tag => tag.name.toLowerCase() === resourceName)?.id
		case 'field': return matchingField(resource, fields.fields.value)?.id
		default: {
			const fitting = connections.fitting(resource.capability ?? '', resource.capabilityVersion ?? 1, resource.features ?? [])
			return fitting.length === 1 ? fitting[0]!.id : undefined
		}
	}
}

watch(() => props.template, (template) => {
	if (loadError.value) {
		emit('ready', false)
		return
	}
	choices.value = Object.fromEntries(template.resources.map(r => [r.key, existing(r) ?? (r.type === 'connection' ? undefined : TEMPLATE_CREATE)]))
	inputs.value = inputDefaults(template.inputs)
	emit('ready', true)
}, { immediate: true })

function fieldTypeName(type: string | null) {
	return t(`fields.types.${type ?? 'text'}`)
}

function options(resource: TemplateResource) {
	const list = resource.type === 'folder'
		? folders.folders.value.map(f => ({ value: f.id, label: folders.path(f.id).map(p => p.name).join(' / '), icon: 'i-lucide-folder' }))
		: resource.type === 'tag'
			? tags.tags.value.map(tag => ({ value: tag.id, label: tag.name, icon: 'i-lucide-tag' }))
			: fields.fields.value
					.filter(f => fieldFits(resource, f))
					.map(f => ({ value: f.id, label: f.label, icon: 'i-lucide-text-cursor-input' }))
	const fits = existing(resource) !== undefined
	return [
		...(fits ? [] : [{ value: TEMPLATE_CREATE, label: resource.type === 'field' ? t('automations.templates.destination.create') : t(`automations.templates.create.${resource.type}`, { name: resource.name }), icon: 'i-lucide-plus' }]),
		...(mustChoose(resource) ? [] : [{ value: TEMPLATE_NONE, label: t('automations.templates.leaveEmpty'), icon: 'i-lucide-circle-dashed' }]),
		...list,
	]
}

/** The trigger uses it, so leaving it empty would start the workflow on every file. */
function mustChoose(resource: TemplateResource) {
	return resource.required && resource.limitsTrigger
}

function connectionHelp(resource: TemplateResource) {
	return resource.capability
		? t('automations.templates.resourceHelp.connection', { capability: connections.capabilityName(resource.capability, resource.capabilityVersion ?? 1) })
		: undefined
}

function suggestionSource(suggestions: NonNullable<TemplateInput['suggestions']>) {
	return { connection: { id: choices.value[suggestions.resource] }, filter: suggestions.filter }
}

function inputError(input: TemplateInput) {
	const problem = inputProblem(input, inputs.value[input.key])
	if (!problem || (problem.code === 'required' && !props.showErrors)) return undefined
	return t(`automations.templates.inputProblems.${problem.code}`, { ...problem })
}
</script>
