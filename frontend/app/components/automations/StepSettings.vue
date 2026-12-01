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
  variant?: 'inline' | 'expanded'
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
  configure: []
  test: []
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
  stepId: props.step.id,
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

function hideLabel(section: InspectorSection, key: string, schema: SettingSchema) {
  return !!section.group && visible(section.fields)[0]?.[0] === key && catalogue.settingTitle(props.node, [key], schema) === catalogue.groupLabel(props.node, section.group)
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

const expanded = computed(() => props.variant === 'expanded')
const surface = computed(() => props.trigger ? 'inline' : props.node?.surface ?? 'inline')
const summaryOnly = computed(() => !expanded.value && surface.value === 'expanded')
const advancedFields = computed(() => sections.value.find(s => s.kind === 'advanced')?.fields ?? [])

function sectionName(section: InspectorSection) {
  return sectionTitle(section) || t('automations.inspector.sections.main')
}

const summaries = computed(() => sections.value
  .filter(s => s.kind !== 'advanced' && visible(s.fields).length)
  .map(s => ({ id: s.id, title: sectionName(s), summary: summary(s) || t('automations.configure.notSet'), errors: fieldIssues(s.fields) })))

const sectionPrefix = useId()
const scroller = ref<HTMLElement | null>(null)
const active = ref('overview')

const navItems = computed(() => {
  const items: { id: string, label: string, errors: number }[] = [{ id: 'overview', label: t('automations.configure.overview'), errors: 0 }]
  if (ruleKey.value) items.push({ id: 'rules', label: t('automations.inspector.sections.rules'), errors: fieldIssues([[ruleKey.value, properties.value[ruleKey.value]!]]) })
  for (const s of sections.value) {
    if (s.kind !== 'advanced' && visible(s.fields).length) items.push({ id: s.id, label: sectionName(s), errors: fieldIssues(s.fields) })
  }
  if (!props.trigger) {
    items.push({ id: 'outputs', label: t('automations.outputs.title'), errors: 0 })
    items.push({ id: 'advanced', label: t('automations.advanced'), errors: advancedErrors.value + fieldIssues(advancedFields.value) })
    items.push({ id: 'test', label: t('automations.configure.test'), errors: 0 })
  }
  return items
})

function anchor(id: string) {
  return `${sectionPrefix}-${id}`
}

function go(id: string) {
  active.value = id
  const el = document.getElementById(anchor(id))
  const root = scroller.value
  if (!el || !root) return
  root.scrollTo({ top: el.getBoundingClientRect().top - root.getBoundingClientRect().top + root.scrollTop, behavior: 'smooth' })
}

function onScroll() {
  const root = scroller.value
  if (!root) return
  const top = root.getBoundingClientRect().top + 32
  if (root.scrollTop + root.clientHeight >= root.scrollHeight - 4) {
    active.value = navItems.value.at(-1)?.id ?? 'overview'
    return
  }
  let current = navItems.value[0]?.id ?? 'overview'
  for (const item of navItems.value) {
    const el = document.getElementById(anchor(item.id))
    if (el && el.getBoundingClientRect().top <= top) current = item.id
  }
  active.value = current
}

const hasSettings = computed(() => sections.value.some(s => s.fields.length) || !!ruleKey.value)
</script>


<template>
  <div class="flex-1 flex flex-col min-h-0 h-full" :data-testid="expanded ? 'step-configure-dialog' : 'step-settings'">
    <header class="sticky top-0 z-10 bg-default border-b border-default flex items-center gap-2" :class="expanded ? 'px-6 py-4' : 'px-4 py-3'">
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
          @keydown.esc.prevent.stop="name = step.name ?? ''; renaming = false"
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
      <UTooltip v-if="!expanded && surface !== 'inline'" :text="t('automations.configure.open')">
        <UButton icon="i-lucide-maximize-2" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.configure.open')" data-testid="step-expand" @click="emit('configure')" />
      </UTooltip>
      <UButton v-if="trigger && !readonly" icon="i-lucide-replace" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.changeTrigger')" data-testid="change-trigger" @click="emit('changeTrigger')" />
      <UDropdownMenu v-else-if="!readonly" :items="actions" :content="{ align: 'end' }">
        <UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.inspector.more')" data-testid="step-more" />
      </UDropdownMenu>
      <UButton
        :icon="expanded ? 'i-lucide-minimize-2' : 'i-lucide-x'"
        size="sm"
        color="neutral"
        variant="ghost"
        :aria-label="expanded ? t('automations.configure.close') : t('automations.inspector.close')"
        data-testid="inspector-close"
        @click="emit('close')"
      />
    </header>

    <div class="flex-1 min-h-0 flex">
      <nav v-if="expanded" class="w-52 shrink-0 border-e border-default p-3 overflow-y-auto max-sm:hidden" :aria-label="t('automations.configure.sections')" data-testid="configure-nav">
        <ul class="space-y-0.5">
          <li v-for="item in navItems" :key="item.id">
            <button
              type="button"
              class="w-full flex items-center gap-2 rounded-md px-2.5 py-1.5 text-sm text-start focus-visible:outline-2 focus-visible:outline-primary"
              :class="active === item.id ? 'bg-elevated text-highlighted font-medium' : 'text-muted hover:text-default hover:bg-elevated/50'"
              :aria-current="active === item.id ? 'true' : undefined"
              :data-testid="`configure-nav-${item.id}`"
              @click="go(item.id)"
            >
              <span class="flex-1 min-w-0 truncate">{{ item.label }}</span>
              <UIcon v-if="item.errors" name="i-lucide-circle-alert" class="size-4 shrink-0 text-error" :aria-label="t('automations.inspector.sectionErrors', item.errors)" />
            </button>
          </li>
        </ul>
      </nav>

      <div ref="scroller" class="flex-1 min-w-0 overflow-y-auto" data-testid="inspector-body" @scroll.passive="expanded && onScroll()">
        <section v-if="expanded" :id="anchor('overview')" class="px-6 py-5 space-y-4 scroll-mt-2" data-testid="configure-overview">
          <p v-if="description && !node?.guide" class="text-sm text-default max-w-prose">
            {{ description }}
          </p>
          <AutomationsStepGuide v-if="node" :node="node" />
          <AutomationsStepDisclosure v-if="external && node" :node="node" :settings="step.settings" />
          <UAlert
            v-for="(issue, i) in stepIssues"
            :key="i"
            :color="issue.severity === 'error' ? 'error' : 'warning'"
            variant="subtle"
            :icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
            :description="issue.message"
          />
        </section>

        <div v-else-if="external || stepIssues.length || surface !== 'inline'" class="px-4 pt-4 space-y-3">
          <UButton
            v-if="surface !== 'inline'"
            icon="i-lucide-sliders-horizontal"
            color="neutral"
            variant="outline"
            block
            :label="t('automations.configure.action')"
            data-testid="step-configure"
            @click="emit('configure')"
          />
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
          <dl v-if="summaryOnly" class="px-4 py-4 space-y-2" data-testid="step-summaries">
            <div v-for="row in summaries" :key="row.id" class="flex items-baseline justify-between gap-3 text-sm">
              <dt class="text-muted shrink-0">
                {{ row.title }}
              </dt>
              <dd class="min-w-0 truncate text-end" :class="row.errors ? 'text-error' : 'text-default'">
                {{ row.summary }}
              </dd>
            </div>
          </dl>

          <template v-else>
            <AutomationsInspectorSection v-if="ruleKey" :flat="expanded" :anchor="anchor('rules')" :title="expanded ? t('automations.inspector.sections.rules') : undefined">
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
                :title="expanded ? sectionName(section) : sectionTitle(section)"
                :help="section.group ? catalogue.groupHelp(node, section.group) : undefined"
                :summary="summary(section)"
                :collapsible="!expanded && (section.group?.collapsible ?? false)"
                :configured="configured(section.fields)"
                :errors="fieldIssues(section.fields)"
                :reveal="strict"
                :flat="expanded"
                :anchor="anchor(section.id)"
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
                  :hide-label="hideLabel(section, key, schema)"
                  @update:model-value="update(key, $event)"
                />
              </AutomationsInspectorSection>
            </template>
          </template>

          <p v-if="!hasSettings && trigger" class="px-4 pt-4 text-sm text-muted">
            {{ t('automations.noSettings') }}
          </p>

          <AutomationsInspectorSection
            v-if="!trigger"
            :pref-key="`${node.id}:outputs`"
            :title="t('automations.outputs.title')"
            :help="expanded ? t('automations.configure.outputsHelp') : undefined"
            :summary="t('automations.outputs.count', outputs.length)"
            :collapsible="!expanded"
            :configured="!!testStep"
            :flat="expanded"
            :anchor="anchor('outputs')"
          >
            <AutomationsStepOutputs :node="node" :step-id="step.id" :outputs="outputs" :test-step="expanded ? undefined : testStep" :test-history="testHistory" />
          </AutomationsInspectorSection>
        </template>

        <AutomationsInspectorSection
          v-if="!trigger && !summaryOnly"
          pref-key="advanced"
          :title="t('automations.advanced')"
          :collapsible="!expanded"
          :errors="advancedErrors + fieldIssues(advancedFields)"
          :reveal="true"
          :flat="expanded"
          :anchor="anchor('advanced')"
          data-testid="advanced"
        >
          <AutomationsSettingField
            v-for="[key, schema] in visible(advancedFields)"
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

        <AutomationsInspectorSection
          v-if="expanded && !trigger"
          :title="t('automations.configure.test')"
          :help="t('automations.configure.testHelp')"
          flat
          :anchor="anchor('test')"
        >
          <AutomationsStepTest :node="node" :test-step="testStep" :test-history="testHistory" :readonly="readonly" @test="emit('test')" />
        </AutomationsInspectorSection>
      </div>
    </div>
  </div>
</template>
