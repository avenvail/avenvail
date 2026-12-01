<script setup lang="ts">
export interface FieldContext {
  node: NodeItem | undefined
  settings?: Record<string, unknown>
  choices: ValueChoice[]
  issues: ValidationIssue[]
  suggested: Set<string>
  readonly: boolean
  bindable: boolean
  sourceLabel: (source: string) => string
  unsuggest: (path: string) => void
  touch: (path: string) => void
}

const props = defineProps<{ schema: SettingSchema, name: string, names: string[], path: string, required?: boolean, compact?: boolean, label?: string, preferReference?: boolean }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!

const { t, te } = useI18n()
const catalogue = useWorkflowNodes()
const { folders, refresh: refreshFolders, loaded: foldersLoaded, path: folderPath } = useFolders()
const { tags, refresh: refreshTags, loaded: tagsLoaded } = useTags()
const { fields, refresh: refreshFields, loaded: fieldsLoaded } = useFields()
const connectionStore = useConnections()

const type = computed(() => props.schema['x-type'])
const bindable = computed(() => ctx.value.bindable && !!props.schema['x-bindable'])
const refOnly = computed(() => type.value === 'content' || type.value === 'attachment' || type.value === 'working-attachment')
type Mode = 'literal' | 'ref' | 'template'
const chosenMode = ref<Mode | null>(null)
const mode = computed<Mode>(() => {
  if (refOnly.value) return 'ref'
  if (isRefBinding(model.value)) return 'ref'
  if (isTemplate(model.value)) return 'template'
  if (model.value !== undefined) return 'literal'
  return chosenMode.value ?? (props.preferReference && bindable.value ? 'ref' : 'literal')
})
const label = computed(() => props.label ?? catalogue.settingTitle(ctx.value.node, props.names, props.schema))
const help = computed(() => catalogue.settingDescription(ctx.value.node, props.names, props.schema))
const issues = computed(() => ctx.value.issues.filter(i => i.path === props.path || (i.path?.startsWith(`${props.path}/`) && !hasChildren.value)))
const error = computed(() => issues.value.find(i => i.severity === 'error')?.message)
const warning = computed(() => issues.value.find(i => i.severity === 'warning')?.message)
const suggested = computed(() => ctx.value.suggested.has(props.path))
const hasChildren = computed(() => type.value === 'object' || (type.value === 'list' && !scalarItem(props.schema)))
const fieldId = useId()

if (type.value === 'folder' && !foldersLoaded.value) refreshFolders().catch(() => {})
if (type.value === 'field' && !fieldsLoaded.value) refreshFields().catch(() => {})
if (type.value === 'connection' && !connectionStore.loaded.value) connectionStore.refresh().catch(() => {})

const tokenPicker = computed(() => ctx.value.node?.id === 'tessra.core.file-received' && props.name === 'tokens')
const tokenItems = ref<{ label: string, value: string }[]>([])
if (tokenPicker.value) {
  api<ApiToken[]>('/api/v1/tokens')
    .then((list) => { tokenItems.value = list.filter(tk => !tk.revokedAt && tk.scopes.includes('upload:create')).map(tk => ({ label: tk.name, value: tk.id })) })
    .catch(() => {})
}
if ((type.value === 'tag' || (type.value === 'list' && scalarItem(props.schema)?.['x-type'] === 'tag')) && !tagsLoaded.value) refreshTags().catch(() => {})

function set(value: unknown) {
  ctx.value.unsuggest(props.path)
  ctx.value.touch(props.path)
  model.value = value === '' || value === undefined || (Array.isArray(value) && value.length === 0 && !props.required) ? undefined : value
}

const modes = computed(() => [
  { value: 'literal' as const, label: t('automations.values.literalShort'), title: t('automations.values.literal'), icon: 'i-lucide-type' },
  { value: 'ref' as const, label: t('automations.values.referenceShort'), title: t('automations.values.reference'), icon: 'i-lucide-braces' },
  ...(type.value === 'string' || type.value === 'any' || type.value === 'text'
    ? [{ value: 'template' as const, label: t('automations.values.templateShort'), title: t('automations.values.template'), icon: 'i-lucide-text-cursor-input' }]
    : []),
])

function setMode(next: Mode) {
  if (next === mode.value) return
  const previous = model.value
  chosenMode.value = next
  if (next === 'template') model.value = { template: typeof previous === 'string' ? previous : '' }
  else set(undefined)
  if (next === 'ref') setTimeout(() => { refOpen.value = true }, 50)
  ctx.value.unsuggest(props.path)
}

const refOpen = ref(false)
const insertOpen = ref(false)
const refPath = computed(() => isRefBinding(model.value) ? model.value.ref : '')
const refChoice = computed(() => refPath.value ? findChoice(ctx.value.choices, refPath.value) : undefined)
const refLabel = computed(() => {
  const choice = refChoice.value
  if (!choice) return refPath.value
  const field = choice.path.split('.').slice(choice.path.startsWith('steps.') ? 2 : 1)
  return [ctx.value.sourceLabel(choice.source), ...field.map(f => fieldName(f))].join(' › ')
})

function fieldName(name: string) {
  const key = `automations.fields.${name}`
  return te(key) ? t(key) : name
}

function pickRef(path: string) {
  ctx.value.unsuggest(props.path)
  model.value = { ref: path }
  refOpen.value = false
}

const templateText = computed({
  get: () => isTemplate(model.value) ? model.value.template : '',
  set: (v: string) => { model.value = { template: v } },
})

const templatePreview = computed(() => {
  const text = templateText.value
  if (!text.includes('{{')) return ''
  return text.replace(/\{\{\s*([\w.]+)[^}]*\}\}/g, (_, path: string) => {
    const choice = findChoice(ctx.value.choices, path)
    return `{${choice ? choicePath(choice) : fieldName(path.split('.').pop() ?? path)}}`
  })
})

function choicePath(choice: ValueChoice) {
  const field = choice.path.split('.').slice(choice.path.startsWith('steps.') ? 2 : 1)
  return field.map(f => fieldName(f)).join(' › ')
}

function insert(path: string) {
  templateText.value = `${templateText.value}{{ ${path} }}`
  insertOpen.value = false
}

const enumItems = computed(() => (props.schema.enum ?? []).map(v => ({ label: catalogue.enumLabel(ctx.value.node, props.names, v), value: v })))
const folderItems = computed(() => folders.value
  .map(f => ({ label: folderPath(f.id).map(p => p.name).join(' / '), value: f.id }))
  .sort((a, b) => a.label.localeCompare(b.label)))
const tagItems = computed(() => tags.value.map(tag => ({ label: tag.name, value: tag.id })))
const fieldItems = computed(() => fields.value.map(f => ({ label: f.label, value: f.id })))
const connectionItems = computed(() => connectionStore
  .fitting(props.schema['x-capability'] ?? '', props.schema['x-capability-version'] ?? 1, props.schema['x-features'] ?? [])
  .map(c => ({ label: c.name, value: c.id, icon: connectionStore.type(c.typeId)?.icon || 'i-lucide-plug', description: connectionStore.typeName(c.typeId) })))
const connectionNeeds = computed(() => {
  const capability = props.schema['x-capability'] ?? ''
  const capabilityKey = `${capability}@${props.schema['x-capability-version'] ?? 1}`
  const features = (props.schema['x-features'] ?? []).map(f => connectionStore.featureName(capabilityKey, f))
  const name = connectionStore.capabilityName(capability, props.schema['x-capability-version'] ?? 1)
  return features.length ? t('automations.values.connectionNeedsFeatures', { capability: name, features: features.join(', ') }) : t('automations.values.connectionNeeds', { capability: name })
})

const literalText = computed({
  get: () => model.value === undefined || model.value === null ? '' : String(model.value),
  set: (v: string) => set(v),
})

const modelText = computed({
  get: () => typeof model.value === 'string' && model.value ? model.value : undefined,
  set: (v: string | undefined) => set(v),
})

const siblingConnection = computed(() => {
  const key = Object.entries(ctx.value.node?.settings.properties ?? {}).find(([, s]) => s['x-type'] === 'connection' && s['x-capability'] === 'ai.chat')?.[0]
  return key ? (ctx.value.settings?.[key] as { id?: string } | undefined)?.id : undefined
})

const anyText = computed({
  get: () => model.value === undefined || model.value === null ? '' : typeof model.value === 'object' ? JSON.stringify(model.value) : String(model.value),
  set: (v: string) => {
    const trimmed = v.trim()
    if (trimmed !== '' && /^-?\d+(\.\d+)?$/.test(trimmed)) set(Number(trimmed))
    else if (trimmed === 'true' || trimmed === 'false') set(trimmed === 'true')
    else set(v)
  },
})

const numberValue = computed({
  get: () => typeof model.value === 'number' ? model.value : undefined,
  set: (v: number | undefined | null) => set(v ?? undefined),
})

const boolValue = computed({
  get: () => typeof model.value === 'boolean' ? model.value : props.schema.default === true,
  set: (v: boolean) => set(v),
})

const dateValue = computed({
  get: () => {
    if (typeof model.value !== 'string') return ''
    const d = new Date(model.value)
    if (Number.isNaN(d.getTime())) return ''
    const local = new Date(d.getTime() - d.getTimezoneOffset() * 60_000)
    return local.toISOString().slice(0, 16)
  },
  set: (v: string) => set(v ? new Date(v).toISOString() : undefined),
})

const listValue = computed({
  get: () => Array.isArray(model.value) ? model.value as string[] : [],
  set: (v: string[]) => set(v),
})

const idValue = computed({
  get: () => (model.value as { id?: string } | undefined)?.id,
  set: (v: string | undefined) => set(v ? { id: v } : undefined),
})

const idsValue = computed({
  get: () => Array.isArray(model.value) ? (model.value as { id: string }[]).map(v => v?.id).filter(Boolean) : [],
  set: (v: string[]) => set(v.map(id => ({ id }))),
})

const item = computed(() => type.value === 'list' ? scalarItem(props.schema) : null)
const itemSchema = computed(() => (props.schema.items as ObjectSchema | undefined))
const rows = computed(() => Array.isArray(model.value) ? model.value as Record<string, unknown>[] : [])
const objectValue = computed(() => (model.value && typeof model.value === 'object' && !Array.isArray(model.value) && mode.value === 'literal' ? model.value : {}) as Record<string, unknown>)

function updateRow(index: number, key: string, value: unknown) {
  const next = rows.value.map(r => ({ ...r }))
  if (value === undefined) delete next[index]![key]
  else next[index]![key] = value
  model.value = next
}

function rowLabel(row: Record<string, unknown>, index: number) {
  const named = Object.values(row).find(v => typeof v === 'string' && v.trim())
  return typeof named === 'string' ? named : t('automations.values.item', { n: index + 1 })
}

function addRow() {
  model.value = [...rows.value, {}]
}

function removeRow(index: number) {
  const next = rows.value.filter((_, i) => i !== index)
  model.value = next.length || props.required ? next : undefined
}

function updateObject(key: string, value: unknown) {
  const next = { ...objectValue.value }
  if (value === undefined) delete next[key]
  else next[key] = value
  model.value = Object.keys(next).length ? next : undefined
}

function sortedFields(schema: ObjectSchema | undefined) {
  return schema ? sortedSettings(schema) : { main: [], advanced: [], required: new Set<string>() }
}

function leave(e: FocusEvent) {
  const field = e.currentTarget as HTMLElement
  if (!field.contains(e.relatedTarget as Node | null)) ctx.value.touch(props.path)
}

const maxItems = computed(() => props.schema.maxItems ?? 20)
</script>

<template>
  <UFormField
    :label="label"
    :description="hasChildren ? help : undefined"
    :help="hasChildren ? undefined : help"
    :required="required"
    :error="error"
    :size="compact ? 'sm' : 'md'"
    :name="path"
    :ui="{ container: 'mt-1' }"
    :data-testid="`setting-${path}`"
    :data-issue="error ? 'error' : warning ? 'warning' : undefined"
    @focusout="leave"
  >
    <template v-if="suggested || (bindable && !ctx.readonly && !refOnly)" #hint>
      <div class="flex items-center gap-1.5">
        <UBadge v-if="suggested" color="neutral" variant="subtle" size="sm" icon="i-lucide-sparkles">
          {{ t('automations.values.suggested') }}
        </UBadge>
        <div v-if="bindable && !ctx.readonly && !refOnly" class="flex rounded-md bg-elevated p-0.5" role="radiogroup" :aria-label="t('automations.values.mode', { name: label })" data-testid="value-mode">
          <button
            v-for="m in modes"
            :key="m.value"
            type="button"
            role="radio"
            :aria-checked="mode === m.value"
            :title="m.title"
            class="px-1.5 py-0.5 rounded text-xs leading-4 focus-visible:outline-2 focus-visible:outline-primary"
            :class="mode === m.value ? 'bg-default text-highlighted shadow-xs' : 'text-muted hover:text-default'"
            :data-testid="`value-mode-${m.value}`"
            @click="setMode(m.value)"
          >
            {{ m.label }}
          </button>
        </div>
      </div>
    </template>

    <div class="flex items-start gap-1">
      <div class="flex-1 min-w-0">
        <UPopover v-if="mode === 'ref'" v-model:open="refOpen" :content="{ align: 'start' }">
          <UButton
            :id="fieldId"
            color="neutral"
            variant="outline"
            :icon="refChoice?.mayBeMissing ? 'i-lucide-triangle-alert' : 'i-lucide-braces'"
            :label="refPath ? refLabel : t('automations.values.choose')"
            :disabled="ctx.readonly"
            class="w-full justify-start font-normal"
            :ui="{ label: 'truncate', leadingIcon: refChoice?.mayBeMissing ? 'text-warning' : 'text-muted' }"
            data-testid="value-ref"
          />
          <template #content>
            <AutomationsValueTree :choices="ctx.choices" :want="type" :source-label="ctx.sourceLabel" @pick="pickRef" />
          </template>
        </UPopover>

        <div v-else-if="mode === 'template'" class="space-y-1">
          <UTextarea :id="fieldId" v-model="templateText" :rows="2" autoresize :disabled="ctx.readonly" class="w-full font-mono" data-testid="value-template" />
          <p v-if="templatePreview" class="text-meta text-muted" data-testid="template-preview">
            {{ t('automations.values.preview', { text: templatePreview }) }}
          </p>
          <UPopover v-model:open="insertOpen" :content="{ align: 'start' }">
            <UButton size="xs" color="neutral" variant="link" icon="i-lucide-plus" :label="t('automations.values.insert')" :disabled="ctx.readonly" class="px-0" />
            <template #content>
              <AutomationsValueTree :choices="ctx.choices" want="any" :source-label="ctx.sourceLabel" @pick="insert" />
            </template>
          </UPopover>
        </div>

        <template v-else>
          <USelect v-if="schema.enum" :id="fieldId" :model-value="(model as string | undefined) ?? (schema.default as string | undefined)" :items="enumItems" :disabled="ctx.readonly" class="w-full" @update:model-value="set" />
          <AiModelPicker v-else-if="schema['x-editor'] === 'ai-model'" :id="fieldId" v-model="modelText" :connection-id="siblingConnection" inherit :disabled="ctx.readonly" />
          <USwitch v-else-if="type === 'boolean'" :id="fieldId" v-model="boolValue" :disabled="ctx.readonly" />
          <UInputNumber v-else-if="type === 'number'" :id="fieldId" v-model="numberValue" :min="schema.minimum" :max="schema.maximum" :disabled="ctx.readonly" class="w-full" />
          <UInput v-else-if="type === 'date-time'" :id="fieldId" v-model="dateValue" type="datetime-local" :disabled="ctx.readonly" class="w-full" />
          <UInput v-else-if="type === 'duration'" :id="fieldId" v-model="literalText" placeholder="P7D" :disabled="ctx.readonly" class="w-full font-mono" />
          <USelectMenu v-else-if="tokenPicker" :id="fieldId" v-model="listValue" :items="tokenItems" value-key="value" multiple :placeholder="t('automations.values.chooseTokens')" :disabled="ctx.readonly" class="w-full" />
          <UInputTags v-else-if="type === 'string-list'" :id="fieldId" v-model="listValue" :max="maxItems" :disabled="ctx.readonly" class="w-full" />
          <USelectMenu v-else-if="type === 'folder'" :id="fieldId" v-model="idValue" :items="folderItems" value-key="value" :placeholder="t('automations.values.chooseFolder')" :disabled="ctx.readonly" class="w-full" />
          <USelectMenu v-else-if="type === 'field'" :id="fieldId" v-model="idValue" :items="fieldItems" value-key="value" :placeholder="t('automations.values.chooseField')" :disabled="ctx.readonly" class="w-full">
            <template #empty>
              <NuxtLink to="/settings/fields" class="text-sm text-muted hover:text-highlighted">
                {{ t('automations.values.noFields') }}
              </NuxtLink>
            </template>
          </USelectMenu>
          <USelectMenu v-else-if="type === 'connection'" :id="fieldId" v-model="idValue" :items="connectionItems" value-key="value" :placeholder="t('automations.values.chooseConnection')" :disabled="ctx.readonly" class="w-full" data-testid="connection-picker">
            <template #empty>
              <div class="text-sm text-muted space-y-1 text-start">
                <p>{{ connectionNeeds }}</p>
                <NuxtLink to="/automations?tab=connections" class="text-highlighted hover:underline">
                  {{ t('automations.values.addConnection') }}
                </NuxtLink>
              </div>
            </template>
          </USelectMenu>
          <USelectMenu v-else-if="type === 'tag'" :id="fieldId" v-model="idValue" :items="tagItems" value-key="value" :placeholder="t('automations.values.chooseTag')" :disabled="ctx.readonly" class="w-full" />
          <p v-else-if="type === 'file'" class="text-sm text-muted py-1.5">
            {{ t('automations.values.runFile') }}
          </p>
          <USelectMenu v-else-if="item?.['x-type'] === 'tag'" :id="fieldId" v-model="idsValue" :items="tagItems" value-key="value" multiple :placeholder="t('automations.values.chooseTags')" :disabled="ctx.readonly" class="w-full" />
          <UInputTags v-else-if="item" :id="fieldId" v-model="listValue" :max="maxItems" :disabled="ctx.readonly" class="w-full" />
          <div v-else-if="type === 'list'" class="space-y-2">
            <div v-for="(row, i) in rows" :key="i" class="rounded-md bg-elevated/50 p-3 space-y-2 relative" :data-testid="`row-${path}-${i}`">
              <div class="flex items-center justify-between">
                <span class="text-sm font-medium text-highlighted truncate">{{ rowLabel(row, i) }}</span>
                <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.values.removeItem', { n: i + 1 })" :disabled="ctx.readonly" @click="removeRow(i)" />
              </div>
              <AutomationsSettingField
                v-for="[key, child] in [...sortedFields(itemSchema).main, ...sortedFields(itemSchema).advanced]"
                :key="key"
                :model-value="row[key]"
                :schema="child"
                :name="key"
                :names="[...names, key]"
                :path="pointer(pointer(path, i), key)"
                :required="sortedFields(itemSchema).required.has(key)"
                compact
                @update:model-value="updateRow(i, key, $event)"
              />
            </div>
            <UButton icon="i-lucide-plus" size="sm" color="neutral" variant="outline" :label="t('automations.values.addItem')" :disabled="ctx.readonly || rows.length >= maxItems" data-testid="add-row" @click="addRow" />
          </div>
          <div v-else-if="type === 'object'" class="space-y-2 border-s border-default ps-3">
            <AutomationsSettingField
              v-for="[key, child] in Object.entries(schema.properties ?? {})"
              :key="key"
              :model-value="objectValue[key]"
              :schema="child"
              :name="key"
              :names="[...names, key]"
              :path="pointer(path, key)"
              :required="schema.required?.includes(key)"
              compact
              @update:model-value="updateObject(key, $event)"
            />
          </div>
          <UInput v-else-if="type === 'any'" :id="fieldId" v-model="anyText" :disabled="ctx.readonly" class="w-full" />
          <UTextarea v-else-if="schema['x-multiline']" :id="fieldId" v-model="literalText" :maxlength="schema.maxLength" autoresize :disabled="ctx.readonly" class="w-full" />
          <UInput v-else :id="fieldId" v-model="literalText" :maxlength="schema.maxLength" :disabled="ctx.readonly" class="w-full" />
        </template>
      </div>
    </div>
    <p v-if="warning && !error" class="mt-1 text-sm text-warning flex items-start gap-1">
      <UIcon name="i-lucide-triangle-alert" class="size-4 shrink-0 mt-0.5" />
      <span>{{ warning }}</span>
    </p>
  </UFormField>
</template>
