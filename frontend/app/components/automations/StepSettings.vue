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
  sourceLabel: (source: string) => string
}>()
const emit = defineEmits<{
  change: []
  unsuggest: [path: string]
  touch: [path: string]
  rename: [name: string]
  changeTrigger: []
  duplicate: []
  remove: []
}>()

const { t } = useI18n()
const catalogue = useWorkflowNodes()

const ctx = computed<FieldContext>(() => ({
  node: props.node,
  settings: props.step.settings,
  choices: props.choices,
  issues: props.issues,
  suggested: props.suggested,
  readonly: props.readonly,
  bindable: !props.trigger,
  sourceLabel: props.sourceLabel,
  unsuggest: path => emit('unsuggest', path),
  touch: path => emit('touch', path),
}))
provide('workflow-field', ctx)

const groups = computed(() => props.node ? sortedSettings(props.node.settings) : { main: [], advanced: [], required: new Set<string>() })

function isRuleList(schema: SettingSchema) {
  const item = (schema.items as ObjectSchema | undefined)?.properties
  return schema['x-type'] === 'list' && !!item?.value && !!item.operator
}

const ruleKey = computed(() => groups.value.main.find(([, schema]) => isRuleList(schema))?.[0])
const matchSchema = computed(() => ruleKey.value ? props.node?.settings.properties?.match : undefined)
const mainFields = computed(() => groups.value.main.filter(([key]) => key !== ruleKey.value && !(matchSchema.value && key === 'match')))

const renaming = ref(false)
const nameInput = ref<{ inputRef?: HTMLInputElement } | null>(null)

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

function update(key: string, value: unknown) {
  if (value === undefined) delete props.step.settings[key]
  else props.step.settings[key] = value
  emit('change')
}

const onErrorItems = computed(() => (['fail', 'continue', 'route'] as OnError[])
  .filter(v => v !== 'continue' || props.singlePort)
  .map(v => ({ label: t(`automations.onError.${v}`), value: v })))

function setOnError(value: OnError) {
  if (value === 'fail') delete props.step.onError
  else props.step.onError = value
  emit('change')
}

const stepIssues = computed(() => props.issues.filter(i => !i.path || i.path === '/type' || i.path === '/onError' || i.path.startsWith('/edges')))
const advancedOpen = ref(false)
const hasAdvancedIssue = computed(() => props.issues.some(i => i.path === '/onError' || groups.value.advanced.some(([k]) => i.path?.startsWith(`/${k}`))))
watch(hasAdvancedIssue, v => { if (v) advancedOpen.value = true }, { immediate: true })

const { byId: connectionsById, loaded: connectionsLoaded, refresh: refreshConnections } = useConnections()
const external = computed(() => !!props.node && (props.node.externalMutation || props.node.externalProcessing))
if (external.value && !connectionsLoaded.value) refreshConnections().catch(() => {})
const destination = computed(() => {
  if (!props.node || !external.value) return null
  const key = Object.entries(props.node.settings.properties ?? {}).find(([, s]) => s['x-type'] === 'connection')?.[0]
  const id = key ? (props.step.settings[key] as { id?: string } | undefined)?.id : undefined
  const connection = id ? connectionsById.value.get(id) : undefined
  let host = ''
  try {
    host = connection?.endpoint ? new URL(connection.endpoint).host : ''
  }
  catch {
    host = connection?.endpoint ?? ''
  }
  return { connection, host }
})
const externalNote = computed(() => {
  const node = props.node
  if (!node || !destination.value) return ''
  const sendsContent = Object.entries(node.settings.properties ?? {}).some(([key, schema]) => schema['x-type'] === 'content' && props.step.settings[key] != null)
  const data = t(`automations.inspector.data.${sendsContent ? 'file-content' : node.dataTransmitted}`)
  const where = destination.value.connection
    ? (destination.value.host ? t('automations.inspector.toHost', { name: destination.value.connection.name, host: destination.value.host }) : destination.value.connection.name)
    : t('automations.inspector.toService')
  return node.dataTransmitted === 'none'
    ? t('automations.inspector.changesOutside', { where })
    : t('automations.inspector.sendsTo', { data, where })
})

const name = ref(props.step.name ?? '')
watch(() => props.step.id, () => { name.value = props.step.name ?? '' })
</script>

<template>
  <div class="space-y-5" data-testid="step-settings">
    <div class="flex items-start gap-2">
      <UIcon :name="node?.icon || 'i-lucide-puzzle'" class="size-5 shrink-0 mt-0.5 text-muted" />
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
        <p v-else class="font-medium text-highlighted truncate" data-testid="step-title">
          {{ trigger ? catalogue.nodeName(node, step.type) : step.name || catalogue.nodeName(node, step.type) }}
        </p>
        <p class="text-sm text-muted">
          {{ trigger ? t('automations.trigger') : step.name ? catalogue.nodeName(node, step.type) : catalogue.nodeDescription(node) }}
        </p>
        <p v-if="node && !isFirstParty(node.pluginId)" class="text-meta text-dimmed mt-0.5">
          {{ t('automations.providedBy', { plugin: node.pluginId }) }}
        </p>
      </div>
      <UButton v-if="trigger && !readonly" icon="i-lucide-replace" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.changeTrigger')" data-testid="change-trigger" @click="emit('changeTrigger')" />
      <UDropdownMenu v-else-if="!readonly" :items="actions" :content="{ align: 'end' }">
        <UButton icon="i-lucide-ellipsis" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.inspector.more')" data-testid="step-more" />
      </UDropdownMenu>
    </div>

    <div v-if="externalNote && !trigger" class="flex items-start gap-2 text-sm text-muted" data-testid="step-external">
      <UIcon name="i-lucide-globe" class="size-4 shrink-0 mt-0.5" />
      <div>
        <p>{{ externalNote }}</p>
        <p v-if="node?.retrySafety !== 'safe'" class="text-meta">
          {{ t(`automations.inspector.retry.${node!.retrySafety}`) }}
        </p>
      </div>
    </div>

    <UAlert
      v-for="(issue, i) in stepIssues"
      :key="i"
      :color="issue.severity === 'error' ? 'error' : 'warning'"
      variant="subtle"
      :icon="issue.severity === 'error' ? 'i-lucide-circle-alert' : 'i-lucide-triangle-alert'"
      :description="issue.message"
    />


    <template v-if="node">
      <AutomationsConditionRules
        v-if="ruleKey"
        :rules="step.settings[ruleKey] as Record<string, unknown>[] | undefined"
        :match="step.settings.match as string | undefined"
        :schema="node.settings.properties![ruleKey]!"
        :match-schema="matchSchema"
        :path="`/${ruleKey}`"
        :names="[ruleKey]"
        @update:rules="update(ruleKey!, $event)"
        @update:match="update('match', $event)"
      />
      <AutomationsSettingField
        v-for="[key, schema] in mainFields"
        :key="key"
        :model-value="step.settings[key]"
        :schema="schema"
        :name="key"
        :names="[key]"
        :path="`/${key}`"
        :required="groups.required.has(key)"
        @update:model-value="update(key, $event)"
      />
      <p v-if="!groups.main.length && !groups.advanced.length && trigger" class="text-sm text-muted">
        {{ t('automations.noSettings') }}
      </p>
    </template>

    <UCollapsible v-if="!trigger" v-model:open="advancedOpen" class="border-t border-default pt-3">
      <UButton
        color="neutral"
        variant="ghost"
        :label="t('automations.advanced')"
        trailing-icon="i-lucide-chevron-down"
        class="px-0 -mx-0 w-full justify-between"
        :ui="{ trailingIcon: 'transition-transform group-data-[state=open]:rotate-180' }"
        data-testid="advanced"
      />
      <template #content>
        <div class="space-y-5 pt-3">
          <AutomationsSettingField
            v-for="[key, schema] in groups.advanced"
            :key="key"
            :model-value="step.settings[key]"
            :schema="schema"
            :name="key"
            :names="[key]"
            :path="`/${key}`"
            :required="groups.required.has(key)"
            @update:model-value="update(key, $event)"
          />
          <UFormField :label="t('automations.inspector.stepId')" :help="t('automations.inspector.stepIdHelp', { id: step.id })">
            <p class="font-mono text-sm text-default" data-testid="step-id">
              {{ step.id }}
            </p>
          </UFormField>
          <UFormField :label="t('automations.onError.label')" :help="t(`automations.onError.${step.onError ?? 'fail'}Help`)">
            <USelect :model-value="step.onError ?? 'fail'" :items="onErrorItems" :disabled="readonly" class="w-full" data-testid="on-error" @update:model-value="setOnError($event as OnError)" />
          </UFormField>
        </div>
      </template>
    </UCollapsible>
  </div>
</template>
