<template>
	<div class="grid gap-6 lg:grid-cols-5 items-start" data-testid="template-detail">
		<div class="lg:col-span-3 space-y-6 min-w-0">
			<div class="flex items-start gap-3">
				<div class="size-11 shrink-0 rounded-lg bg-primary/10 text-primary flex items-center justify-center">
					<UIcon :name="templateIcon(template)" class="size-6" />
				</div>
				<div class="min-w-0 space-y-1">
					<h2 class="text-xl font-semibold text-highlighted" data-testid="template-title">
						{{ template.name }}
					</h2>
					<p v-if="template.description" class="text-muted">
						{{ template.description }}
					</p>
					<p v-if="imported" class="text-meta text-muted">
						{{ t('automations.templates.importedHelp') }}
					</p>
				</div>
			</div>

			<UAlert
				v-if="!template.available"
				color="warning"
				variant="subtle"
				icon="i-lucide-circle-slash"
				:title="t('automations.templates.unavailableTitle')"
				:description="unavailableHelp"
				data-testid="template-unavailable"
			>
				<template v-if="template.unavailable === 'plugin-off'" #actions>
					<AppDocsLink path="/self-hosting/configuration#plugins" :label="t('automations.templates.enableDocs')" />
				</template>
			</UAlert>

			<section v-if="template.capabilities.length" class="space-y-2">
				<h3 class="text-sm font-semibold text-highlighted">
					{{ t('automations.templates.requires') }}
				</h3>
				<div class="flex flex-wrap gap-1.5">
					<AutomationsTemplateCapability v-for="capability in sortCapabilities(template.capabilities)" :key="capability" :capability="capability" size="md" />
				</div>
			</section>

			<section v-if="template.definition" class="space-y-2">
				<h3 class="text-sm font-semibold text-highlighted">
					{{ t('automations.templates.preview') }}
				</h3>
				<div class="border border-default rounded-lg overflow-hidden bg-muted/40" data-testid="template-preview" :style="{ height: `${previewHeight}px` }">
					<AutomationsWorkflowCanvas :definition="definition" :ports-of="portsOf" :fit-min-zoom="0.4" :resource-names="resourceNames" vertical readonly />
				</div>
			</section>

			<section v-if="template.overview.length" class="space-y-2">
				<h3 class="text-sm font-semibold text-highlighted">
					{{ t('automations.templates.whatHappens') }}
				</h3>
				<ol class="space-y-2" data-testid="template-overview">
					<li v-for="(line, i) in template.overview" :key="i" class="flex gap-3 text-sm">
						<span class="size-5 shrink-0 rounded-full bg-elevated text-muted text-meta flex items-center justify-center tabular-nums">{{ i + 1 }}</span>
						<span>{{ line }}</span>
					</li>
				</ol>
			</section>
		</div>

		<div class="lg:col-span-2 lg:sticky lg:top-0 border border-default rounded-lg flex flex-col lg:max-h-[calc(100dvh-8rem)]">
			<div class="px-4 py-3 border-b border-default">
				<h3 class="font-semibold text-highlighted">
					{{ t('automations.templates.setup') }}
				</h3>
			</div>
			<form id="template-create" class="p-4 space-y-6 overflow-y-auto min-h-0" @submit.prevent="create">
				<Suspense>
					<AutomationsTemplateSetup
						v-model:choices="choices"
						v-model:inputs="inputs"
						v-model:name="name"
						:template="template"
						:disabled="!template.available"
						:show-errors="attempted"
						@ready="setupReady = $event"
					/>
					<template #fallback>
						<div class="space-y-3">
							<USkeleton v-for="n in 3" :key="n" class="h-9 w-full" />
						</div>
					</template>
				</Suspense>

				<section class="space-y-2" data-testid="template-summary">
					<h3 class="text-sm font-semibold text-highlighted">
						{{ t('automations.templates.sections.summary') }}
					</h3>
					<ul class="text-sm space-y-1">
						<li class="flex items-center gap-2">
							<UIcon name="i-lucide-workflow" class="size-4 text-muted" />
							{{ t('automations.templates.summary.workflow') }}
						</li>
						<li v-for="(count, type) in created" :key="type" class="flex items-center gap-2">
							<UIcon :name="summaryIcons[type]" class="size-4 text-muted" />
							{{ t(`automations.templates.summary.${type}`, count ?? 0) }}
						</li>
						<li v-if="unfinished" class="flex items-center gap-2 text-warning" data-testid="template-unfinished">
							<UIcon name="i-lucide-circle-dashed" class="size-4" />
							{{ t('automations.templates.summary.later', unfinished) }}
						</li>
					</ul>
				</section>
			</form>
			<div class="sticky bottom-0 px-4 py-3 border-t border-default bg-default rounded-b-lg space-y-2">
				<UButton
					type="submit"
					form="template-create"
					block
					:loading="creating"
					:disabled="!template.available || !setupReady"
					data-testid="template-create"
				>
					{{ t('automations.templates.createButton') }}
				</UButton>
				<p class="text-meta text-muted">
					{{ t('automations.templates.draftNote') }}
					<AppDocsLink path="/automations/templates" class="align-baseline" />
				</p>
			</div>
		</div>
	</div>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const props = defineProps<{ template: TemplateItem, imported?: unknown }>()

const { t, te, locale } = useI18n()
const catalogue = useWorkflowNodes()
const notifyError = useErrorToast()

await catalogue.load()

const name = ref(props.template.name)
const choices = ref<Record<string, string | undefined>>({})
const inputs = ref<Record<string, TemplateInputValue>>({})
const attempted = ref(false)
const setupReady = ref(false)
const creating = ref(false)

watch(() => props.template, (item) => {
	name.value = item.name
	attempted.value = false
})

const definition = computed(() => props.template.definition as unknown as WorkflowDefinition)
provide(workflowZoneKey, computed(() => zoneOverride(definition.value, 'workflow') ?? accountTimeZone()))
const graph = computed(() => new WorkflowGraph(definition.value))
const resourceNames = computed(() => Object.fromEntries(props.template.resources.map(r => [r.key, r.name])))
const previewHeight = computed(() => Math.min(900, Math.max(280, (Math.max(0, ...Array.from(layoutGraph(graph.value, undefined, true).values(), p => p.y)) + 96) * 0.8 + 48)))

function portsOf(stepId: string) {
	const node = catalogue.find(graph.value.step(stepId)?.type)
	const used = definition.value.edges.filter(e => e.from === stepId).map(e => e.port ?? 'next')
	return [...new Set([...node?.ports ?? ['next'], ...used])]
}

const unavailableHelp = computed(() => {
	const item = props.template
	if (item.unavailable === 'plugin-off') {
		const short = item.pluginId?.replace(/^avenvail\./, '') ?? ''
		const key = `automations.templates.plugins.${short}`
		return t('automations.templates.unavailableHelp.pluginOff', { plugin: te(key, 'en') ? t(key) : item.pluginId, id: item.pluginId })
	}
	return t('automations.templates.unavailableHelp.stepsMissing', { steps: item.missing.join(', ') })
})

const summaryIcons: Record<string, string> = { folder: 'i-lucide-folder', tag: 'i-lucide-tag', field: 'i-lucide-text-cursor-input', connection: 'i-lucide-plug' }
const created = computed(() => creationSummary(props.template.resources, choices.value, TEMPLATE_CREATE))

const unfinished = computed(() => props.template.resources.filter(r => r.required && (!choices.value[r.key] || choices.value[r.key] === TEMPLATE_NONE)).length)

const valid = computed(() => !!name.value.trim() && props.template.inputs.every(i => !inputProblem(i, inputs.value[i.key])))

async function create() {
	attempted.value = true
	if (!valid.value || !props.template.available || !setupReady.value) return
	creating.value = true
	try {
		const source = props.imported !== undefined ? { template: props.imported } : { templateId: props.template.id }
		const { data } = await Api.importWorkflow({
			body: { name: name.value.trim(), ...source, resources: templateResources(choices.value), inputs: inputValues(props.template.inputs, inputs.value) },
			query: { locale: locale.value },
		})
		await navigateTo(`/automations/${data.id}`)
	}
	catch (e) {
		notifyError(t('automations.createError'), e)
	}
	finally {
		creating.value = false
	}
}
</script>
