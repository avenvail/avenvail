<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import type { FieldContext } from './SettingField.vue'

const props = defineProps<{
  step: StepDefinition
  node: NodeItem | undefined
  trigger: boolean
  choices: ValueChoice[]
  issues: ValidationIssue[]
  suggested: Set<string>
  readonly: boolean
  singlePort: boolean
  workflowKind: string
  strict: boolean
  outputs: NodeOutput[]
  testStep?: StepItem
  testHistory: HistoryItem[]
  sourceLabel: (source: string) => string
  sourceIcon: (source: string) => string | undefined
}>()
const emit = defineEmits<{
  change: []
  unsuggest: [path: string]
  touch: [path: string]
  rename: [name: string]
  changeTrigger: []
  duplicate: []
  remove: []
  close: []
}>()

const { t } = useI18n()
const catalogue = useWorkflowNodes()
const docs = useDocs()
const { sectionSummary } = useStepSummary()

function update(key: string, value: unknown) {
  if (value === undefined) delete props.step.settings[key]
  else props.step.settings[key] = value
  emit('change')
}

const ctx = computed<FieldContext>(() => ({
  node: props.node,
  choices: props.choices,
  issues: props.issues,
  suggested: props.suggested,
  readonly: props.readonly,
  bindable: !props.trigger,
  settings: props.step.settings,
  workflowKind: props.workflowKind,
  sourceLabel: props.sourceLabel,
  sourceIcon: props.sourceIcon,
  unsuggest: path => emit('unsuggest', path),
  touch: path => emit('touch', path),
  update,
}))
provide('workflow-field', ctx)

function isRuleList(schema: SettingSchema) {
  const item = (schema.items as ObjectSchema | undefined)?.properties
  return schema['x-type'] === 'list' && !!item?.value && !!item.operator
}

const properties = computed(() => props.node?.settings.properties ?? {})
const required = computed(() => new Set(props.node?.settings.required ?? []))
const ruleKey = computed(() => Object.entries(properties.value).find(([, schema]) => !schema['x-advanced'] && isRuleList(schema))?.[0])
const matchSchema = computed(() => ruleKey.value ? properties.value.match : undefined)
const sections = computed(() => {
  if (!props.node) return []
  return inspectorSections(props.node).map(section => ({
    ...section,
    fields: section.fields.filter(([key]) => key !== ruleKey.value && !(matchSchema.value && key === 'match')),
  }))
})

function offered(key: string, schema: SettingSchema) {
  const choices = schema['x-choices']
  if (!choices) return true
  const value = JSON.stringify(props.step.settings[key] ?? schema.default ?? null)
  const available = choices.filter(c => !c.workflowKind || c.workflowKind === props.workflowKind)
  return available.length > 1 || !available.some(c => JSON.stringify(c.value) === value)
}

function visible(fields: SettingEntry[]) {
  return fields.filter(([key, schema]) => isVisible(schema, props.step.settings, properties.value) && offered(key, schema))
}

function soleField(section: InspectorSection) {
  const shown = visible(section.fields)
  return section.group && shown.length === 1 && catalogue.settingTitle(props.node, [shown[0]![0]], shown[0]![1]) === catalogue.groupLabel(props.node, section.group)
}

function fieldIssues(fields: SettingEntry[]) {
  const keys = fields.flatMap(([key, schema]) => [key, ...(schema['x-editor-with'] ?? [])])
  return props.issues.filter(i => i.severity === 'error' && keys.some(k => i.path === `/${k}` || i.path?.startsWith(`/${k}/`))).length
}

function configured(fields: SettingEntry[]) {
  return fields.some(([key, schema]) => isConfigured(props.step.settings[key], schema) || (schema['x-editor-with'] ?? []).some(k => isConfigured(props.step.settings[k], properties.value[k] ?? schema)))
}

function sectionTitle(section: InspectorSection) {
  if (section.group) return catalogue.groupLabel(props.node, section.group)
  return section.kind === 'input' ? t('automations.inspector.sections.input') : ''
}

function summary(section: InspectorSection) {
  if (!props.node) return ''
  const text = sectionSummary(props.node, section.fields, props.step.settings, props.sourceLabel)
  return text || (section.group ? catalogue.groupEmpty(props.node, section.group) : '')
}

const renaming = ref(false)
const nameInput = ref<{ inputRef?: HTMLInputElement } | null>(null)
const name = ref(props.step.name ?? '')
watch(() => props.step.id, () => { name.value = props.step.name ?? '' })

function startRename() {
  renaming.value = true
  nextTick(() => nameInput.value?.inputRef?.select())
}

function finishRename() {
  renaming.value = false
  emit('rename', name.value)
}

const actions = computed<DropdownMenuItem[][]>(() => [[
  { label: t('automations.inspector.rename'), icon: 'i-lucide-pencil', onSelect: startRename },
  { label: t('automations.duplicate'), icon: 'i-lucide-copy', onSelect: () => emit('duplicate') },
], [
  { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error', onSelect: () => emit('remove') },
]])

const onErrorItems = computed(() => (['fail', 'continue', 'route'] as OnError[])
  .filter(v => v !== 'continue' || props.singlePort)
  .map(v => ({ label: t(`automations.onError.${v}`), value: v })))

function setOnError(value: OnError) {
  if (value === 'fail') delete props.step.onError
  else props.step.onError = value
  emit('change')
}

const stepIssues = computed(() => props.issues.filter(i => !i.path || i.path === '/type' || i.path === '/onError' || i.path.startsWith('/edges')))
const advancedErrors = computed(() => props.issues.filter(i => i.severity === 'error' && i.path === '/onError').length)
const external = computed(() => !!props.node && !props.trigger && (props.node.externalMutation || props.node.externalProcessing))
const title = computed(() => props.trigger ? catalogue.nodeName(props.node, props.step.type) : props.step.name || catalogue.nodeName(props.node, props.step.type))
const subtitle = computed(() => props.trigger ? t('automations.trigger') : props.step.name ? catalogue.nodeName(props.node, props.step.type) : '')
const description = computed(() => catalogue.nodeDescription(props.node))
const docsLink = computed(() => props.node && isFirstParty(props.node.pluginId) ? docs(`/automations/reference/steps#${slug(catalogue.nodeName(props.node))}`) : undefined)

function slug(text: string) {
  return text.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '')
}

const hasSettings = computed(() => sections.value.some(s => s.fields.length) || !!ruleKey.value)
</script>

<template>
  <div class="flex flex-col min-h-0 h-full" data-testid="step-settings">
    <header class="sticky top-0 z-10 bg-default border-b border-default px-4 py-3 flex items-center gap-2">
      <UIcon :name="node?.icon || 'i-lucide-puzzle'" class="size-5 shrink-0 text-muted" />
      <div class="min-w-0 flex-1">
        <UInput
          v-if="renaming"
          ref="nameInput"
          v-model="name"
          :placeholder="catalogue.nodeName(node, step.type)"
          :aria-label="t('automations.inspector.nameLabel')"
          maxlength="100"
          size="sm"
          class="w-full"
          data-testid="step-name"
          @keydown.enter.prevent="finishRename"
          @keydown.esc.prevent="name = step.name ?? ''; renaming = false"
          @blur="finishRename"
        />
        <h2 v-else class="font-medium text-highlighted truncate leading-5" data-testid="step-title" @dblclick="!trigger && !readonly && startRename()">
          {{ title }}
        </h2>
        <p v-if="subtitle && !renaming" class="text-meta text-muted truncate">
          {{ subtitle }}
        </p>
      </div>
      <UPopover v-if="description || docsLink" :content="{ align: 'end' }">
        <UButton icon="i-lucide-circle-help" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.inspector.help')" data-testid="step-help" />
        <template #content>
          <div class="p-3 max-w-72 space-y-2 text-sm">
            <p class="text-default">
              {{ description }}
            </p>
            <p v-if="node && !isFirstParty(node.pluginId)" class="text-meta text-dimmed">
              {{ t('automations.providedBy', { plugin: node.pluginId }) }}
            </p>
            <ULink v-if="docsLink" :to="docsLink" target="_blank" class="inline-flex items-center gap-1 text-meta text-muted hover:text-highlighted">
              {{ t('automations.inspector.docs') }}
              <UIcon name="i-lucide-external-link" class="size-3" />
            </ULink>
          </div>
        </template>
      </UPopover>
      <UButton v-if="trigger && !readonly" icon="i-lucide-replace" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.changeTrigger')" data-testid="change-trigger" @click="emit('changeTrigger')" />
      <UDropdownMenu v-else-if="!readonly" :items="actions" :content="{ align: 'end' }">
        <UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.inspector.more')" data-testid="step-more" />
      </UDropdownMenu>
      <UButton icon="i-lucide-x" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.inspector.close')" data-testid="inspector-close" @click="emit('close')" />
    </header>

    <div class="flex-1 min-h-0 overflow-y-auto" data-testid="inspector-body">
      <div v-if="external || stepIssues.length" class="px-4 pt-4 space-y-3">
        <AutomationsStepDisclosure v-if="external && node" :node="node" :settings="step.settings" />
        <UAlert
          v-for="(issue, i) in stepIssues"
          :key="i"
          :color="issue.severity === 'error' ? 'error' : 'warning'"
          variant="subtle"
          :icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
          :description="issue.message"
        />
      </div>

      <template v-if="node">
        <AutomationsInspectorSection v-if="ruleKey">
          <AutomationsConditionRules
            :rules="step.settings[ruleKey] as Record<string, unknown>[] | undefined"
            :match="step.settings.match as string | undefined"
            :schema="node.settings.properties![ruleKey]!"
            :match-schema="matchSchema"
            :path="`/${ruleKey}`"
            :names="[ruleKey]"
            @update:rules="update(ruleKey!, $event)"
            @update:match="update('match', $event)"
          />
        </AutomationsInspectorSection>

        <template v-for="section in sections" :key="section.id">
          <AutomationsInspectorSection
            v-if="section.kind !== 'advanced' && visible(section.fields).length"
            :pref-key="`${node.id}:${section.id}`"
            :title="sectionTitle(section)"
            :help="section.group ? catalogue.groupHelp(node, section.group) : undefined"
            :summary="summary(section)"
            :collapsible="section.group?.collapsible ?? false"
            :configured="configured(section.fields)"
            :errors="fieldIssues(section.fields)"
            :reveal="strict"
          >
            <AutomationsSettingField
              v-for="[key, schema] in visible(section.fields)"
              :key="key"
              :model-value="step.settings[key]"
              :schema="schema"
              :name="key"
              :names="[key]"
              :path="`/${key}`"
              :required="required.has(key)"
              :hide-label="soleField(section)"
              @update:model-value="update(key, $event)"
            />
          </AutomationsInspectorSection>
        </template>

        <p v-if="!hasSettings && trigger" class="px-4 pt-4 text-sm text-muted">
          {{ t('automations.noSettings') }}
        </p>

        <AutomationsInspectorSection
          v-if="!trigger"
          :pref-key="`${node.id}:outputs`"
          :title="t('automations.outputs.title')"
          :summary="t('automations.outputs.count', outputs.length)"
          collapsible
          :configured="!!testStep"
        >
          <AutomationsStepOutputs :node="node" :step-id="step.id" :outputs="outputs" :test-step="testStep" :test-history="testHistory" />
        </AutomationsInspectorSection>
      </template>

      <AutomationsInspectorSection
        v-if="!trigger"
        pref-key="advanced"
        :title="t('automations.advanced')"
        collapsible
        :errors="advancedErrors + fieldIssues(sections.find(s => s.kind === 'advanced')?.fields ?? [])"
        :reveal="true"
        data-testid="advanced"
      >
        <AutomationsSettingField
          v-for="[key, schema] in visible(sections.find(s => s.kind === 'advanced')?.fields ?? [])"
          :key="key"
          :model-value="step.settings[key]"
          :schema="schema"
          :name="key"
          :names="[key]"
          :path="`/${key}`"
          :required="required.has(key)"
          @update:model-value="update(key, $event)"
        />
        <UFormField :label="t('automations.onError.label')" :help="t(`automations.onError.${step.onError ?? 'fail'}Help`)">
          <USelect :model-value="step.onError ?? 'fail'" :items="onErrorItems" :disabled="readonly" class="w-full" data-testid="on-error" @update:model-value="setOnError($event as OnError)" />
        </UFormField>
        <UFormField :label="t('automations.inspector.stepId')" :help="t('automations.inspector.stepIdHelp', { id: step.id })">
          <p class="font-mono text-sm text-default" data-testid="step-id">
            {{ step.id }}
          </p>
        </UFormField>
      </AutomationsInspectorSection>
    </div>
  </div>
</template>
