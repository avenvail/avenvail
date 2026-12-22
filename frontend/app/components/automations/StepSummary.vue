<template>
	<div class="divide-y divide-default" data-testid="step-summaries">
		<section v-for="block in blocks" :key="block.id" class="px-4 py-3 space-y-1" :data-testid="`summary-${block.id}`">
			<div class="flex items-center gap-2">
				<h3 class="flex-1 min-w-0 flex items-center gap-1.5 text-sm font-medium text-highlighted">
					<span class="truncate">{{ block.title }}</span>
					<UIcon v-if="block.errors" name="i-lucide-circle-alert" class="size-4 shrink-0 text-error" :aria-label="t('automations.inspector.sectionErrors', block.errors)" />
				</h3>
				<UButton
					v-if="!form.ctx.value.readonly"
					size="xs"
					color="neutral"
					variant="link"
					class="-me-1.5"
					:label="t('common.edit')"
					:aria-label="t('automations.summary.editSection', { section: block.title })"
					:data-testid="`summary-edit-${block.id}`"
					@click="emit('edit', block.id)"
				/>
			</div>
			<p
				v-for="(line, i) in block.lines"
				:key="i"
				class="text-sm truncate"
				:class="{
					'text-default': !line.tone,
					'text-muted': line.tone === 'muted',
					'text-error': line.tone === 'error',
					'text-warning': line.tone === 'warning',
					'font-mono text-[13px]': line.mono,
				}"
				:title="line.label ? `${line.label}: ${line.text}` : line.text"
			>
				<span v-if="line.label" class="text-muted">{{ line.label }}: </span>{{ line.text }}
			</p>
		</section>
	</div>
</template>

<script setup lang="ts">
import type { StepForm } from '~/composables/useStepForm'

interface Line { label?: string, text: string, tone?: 'muted' | 'error' | 'warning', mono?: boolean }
interface Block { id: string, title: string, lines: Line[], errors: number }

const props = defineProps<{ step: StepDefinition, sourceLabel: (source: string) => string }>()
const emit = defineEmits<{ edit: [section: string] }>()
const form = inject<StepForm>('workflow-step-form')!
const { t } = useI18n()
const catalogue = useWorkflowNodes()
const summaries = useStepSummary()
const connections = useConnections()
connections.ensure().catch(() => {})

const node = computed(() => form.ctx.value.node)
const settings = computed(() => props.step.settings)
const ai = useAiStepModel(() => node.value, () => settings.value)

function issueAt(key: string) {
	return form.ctx.value.issues.find(i => i.severity === 'error' && (i.path === `/${key}` || i.path?.startsWith(`/${key}/`)))
}

function title(key: string, schema: SettingSchema) {
	return catalogue.settingTitle(node.value, [key], schema)
}

function choice(key: string, schema: SettingSchema, v: unknown) {
	const c = schema['x-choices']?.find(x => JSON.stringify(x.value) === JSON.stringify(v ?? schema.default ?? null))
	return c ? catalogue.choiceLabel(node.value, [key], c) : ''
}

function linesOf(key: string, schema: SettingSchema): Line[] {
	const n = node.value!
	const v = settings.value[key]
	const label = title(key, schema)
	const editor = schema['x-editor']
	const set = isConfigured(v, schema)
	const needed = form.required.value.has(key)

	if (editor === 'ai-model') {
		const effective = ai.effective.value
		if (!ai.inherited.value) return [{ text: String(v), mono: true }]
		return [{ text: effective ? t('automations.summary.modelDefault', { model: effective }) : t('ai.model.useDefault'), tone: 'muted' }]
	}
	if (editor === 'tags') {
		const names = [...summaries.tags(v), ...(Array.isArray(settings.value[schema['x-editor-with']?.[0] ?? '']) ? settings.value[schema['x-editor-with']![0]!] as string[] : [])]
		return names.length ? [{ text: names.join(', ') }] : []
	}
	if (editor === 'folder') {
		const original = summaries.originalFolder(n, schema, settings.value)
		if (original) return [{ label, text: original }]
	}
	if (!set && !(schema['x-type'] === 'boolean' && schema.default === true) && !schema['x-choices']) {
		if (!needed) return []
		return [{ label, text: t('automations.configure.notSet'), tone: issueAt(key) ? 'error' : 'warning' }]
	}
	if (editor === 'ai-categories' || editor === 'ai-values' || (Array.isArray(v) && v.some(x => x && typeof x === 'object' && itemLabel(x)))) {
		const items = (v as unknown[]).map(itemLabel).filter(Boolean)
		const lines: Line[] = [{ text: items.join(', ') }]
		const noMatch = schema['x-editor-with']?.[0]
		if (editor === 'ai-categories' && noMatch) lines.push({ text: settings.value[noMatch] === false ? t('automations.summary.alwaysMatch') : t('automations.summary.allowsNoMatch'), tone: 'muted' })
		return lines
	}
	if (isRefBinding(v) || isTemplate(v)) return [{ label, text: summaries.value(v, props.sourceLabel) }]
	if (schema['x-type'] === 'connection') {
		const name = connections.byId.value.get((v as { id?: string })?.id ?? '')?.name
		return [{ text: name ?? t('automations.values.connectionMissing'), tone: name ? undefined : 'warning' }]
	}
	if (schema['x-choices']) {
		const text = choice(key, schema, v)
		return text ? [{ label, text }] : []
	}
	if (schema['x-type'] === 'boolean') {
		if (v === true || (v === undefined && schema.default === true)) return [{ text: label }]
		return schema.default === true ? [{ text: t('automations.inspector.summary.off', { label }) }] : []
	}
	if (schema.enum) return [{ label, text: catalogue.enumLabel(n, [key], String(v)) }]
	if (schema['x-type'] === 'duration') return [{ label, text: summaries.duration(v) }]
	if (schema['x-type'] === 'folder') return [{ label, text: summaries.folder(v) }]
	if (Array.isArray(v)) return [{ label, text: v.every(x => typeof x !== 'object') ? v.join(', ') : t('automations.inspector.summary.items', { label, n: v.length }) }]
	if (typeof v === 'object') return [{ text: label }]
	return [{ label, text: summaries.value(v, props.sourceLabel) }]
}

function modelProblems(): Line[] {
	return ai.problems.value.map(p => ({
		text: t(`automations.ai.model.${p.support}`, { model: ai.effective.value, feature: t(`automations.ai.check.needs.${p.key}`) }),
		tone: p.support === 'unsupported' ? 'error' : 'warning',
	}))
}

const blocks = computed<Block[]>(() => {
	if (!node.value) return []
	const list: Block[] = []
	if (form.ruleKey.value) {
		const text = summaries.summarize(props.step, props.sourceLabel)
		list.push({
			id: 'rules',
			title: t('automations.inspector.sections.rules'),
			lines: [text ? { text } : { text: t('automations.configure.notSet'), tone: 'warning' }],
			errors: form.fieldIssues([[form.ruleKey.value, form.properties.value[form.ruleKey.value]!]]),
		})
	}
	const caseKey = form.caseKey.value
	if (caseKey) {
		const choices = form.ctx.value.choices
		const on = summaries.value(settings.value.value, props.sourceLabel, choices)
		const cases = (Array.isArray(settings.value[caseKey]) ? settings.value[caseKey] : []) as SwitchCase[]
		const type = caseInputType(conditionValueType(settings.value.value, choices))
		const lines: Line[] = [on ? { label: t('automations.switch.valueTitle'), text: on } : { label: t('automations.switch.valueTitle'), text: t('automations.configure.notSet'), tone: 'warning' }]
		const shown = cases.slice(0, 4).map(c => ({ label: c.port || t('automations.configure.notSet'), text: c.value === undefined || c.value === null ? t('automations.configure.notSet') : summaries.literal(c.value, props.sourceLabel, type, choices) }))
		lines.push(...(cases.length ? shown : [{ text: t('automations.switch.empty'), tone: 'warning' as const }]))
		if (cases.length > 4) lines.push({ text: t('automations.summary.moreCases', { n: cases.length - 4 }), tone: 'muted' })
		list.push({ id: 'cases', title: t('automations.inspector.sections.cases'), lines, errors: form.fieldIssues([[caseKey, form.properties.value[caseKey]!], ['value', form.properties.value.value!]]) })
	}
	for (const section of form.sections.value) {
		if (form.isAdvanced(section)) continue
		const fields = form.visible(section.fields)
		if (!fields.length) continue
		const lines = fields.flatMap(([key, schema]) => linesOf(key, schema))
		if (section.group?.id === 'model' || fields.some(([, s]) => s['x-editor'] === 'ai-model')) lines.push(...modelProblems())
		if (!lines.length && section.group?.addOptional) lines.push({ text: t('automations.summary.nothingAdded'), tone: 'warning' })
		const empty = section.group && node.value ? catalogue.groupEmpty(node.value, section.group) : ''
		if (!lines.length && empty) lines.push({ text: empty, tone: 'muted' })
		if (!lines.length) continue
		list.push({ id: section.id, title: form.sectionName(section), lines, errors: form.fieldIssues(section.fields) })
	}
	return list
})
</script>
