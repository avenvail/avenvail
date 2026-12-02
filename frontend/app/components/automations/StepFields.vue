<script setup lang="ts">
import type { StepForm } from '~/composables/useStepForm'

const props = defineProps<{ section: InspectorSection, wide?: boolean }>()
const form = inject<StepForm>('workflow-step-form')!
const { t } = useI18n()
const catalogue = useWorkflowNodes()

const settings = computed(() => form.ctx.value.settings)
const node = computed(() => form.ctx.value.node)
const addOptional = computed(() => !!props.section.group?.addOptional)
const columns = computed(() => props.wide ? Math.min(Math.max(props.section.group?.columns ?? 1, 1), 2) : 1)
const revealed = useState<Set<string>>(`step-revealed:${form.ctx.value.stepId}`, () => new Set())

function hasIssue(key: string) {
  return form.ctx.value.issues.some(i => i.path === `/${key}` || i.path?.startsWith(`/${key}/`))
}

function optional(key: string) {
  return addOptional.value && !form.required.value.has(key)
}

const all = computed(() => form.visible(props.section.fields))
const shown = computed(() => all.value.filter(([key, schema]) =>
  !optional(key) || isConfigured(settings.value[key], schema) || revealed.value.has(key) || hasIssue(key)))
const addable = computed(() => addOptional.value && !form.ctx.value.readonly ? all.value.filter(entry => !shown.value.includes(entry)) : [])

const added = ref<string | null>(null)

function title(key: string, schema: SettingSchema) {
  return catalogue.settingTitle(node.value, [key], schema)
}

function addLabel(key: string, schema: SettingSchema) {
  return catalogue.settingText(node.value, [key], 'add', t('automations.inspector.addSetting', { name: title(key, schema).toLowerCase() }))
}

function reveal(key: string) {
  revealed.value = new Set(revealed.value).add(key)
  added.value = key
}

function dismiss(key: string) {
  const next = new Set(revealed.value)
  next.delete(key)
  revealed.value = next
  form.update(key, undefined)
}

function spans(schema: SettingSchema) {
  return columns.value > 1 && spansRow(schema)
}

function preferReference(schema: SettingSchema) {
  return !!schema['x-bindable'] && form.ctx.value.bindable
}
</script>

<template>
  <div :class="columns > 1 ? 'grid gap-4 sm:grid-cols-2' : 'space-y-4'">
    <div
      v-for="[key, schema] in shown"
      :key="key"
      class="relative min-w-0"
      :class="{ 'sm:col-span-2': spans(schema) }"
    >
      <AutomationsSettingField
        :model-value="settings[key]"
        :schema="schema"
        :name="key"
        :names="[key]"
        :path="`/${key}`"
        :required="form.required.value.has(key)"
        :hide-label="form.hideLabel(section, key, schema)"
        :prefer-reference="optional(key) && preferReference(schema)"
        :auto-open="added === key"
        @update:model-value="form.update(key, $event)"
      />
      <UButton
        v-if="optional(key) && !form.ctx.value.readonly"
        icon="i-lucide-x"
        size="xs"
        color="neutral"
        variant="ghost"
        class="absolute top-0 end-0"
        :aria-label="t('automations.inspector.removeSetting', { name: title(key, schema) })"
        :data-testid="`remove-${key}`"
        @click="dismiss(key)"
      />
    </div>
    <div v-if="addable.length" class="flex flex-wrap gap-2" :class="{ 'sm:col-span-2': columns > 1 }">
      <UButton
        v-for="[key, schema] in addable"
        :key="key"
        icon="i-lucide-plus"
        size="sm"
        color="neutral"
        variant="ghost"
        :label="addLabel(key, schema)"
        :data-testid="`add-${key}`"
        @click="reveal(key)"
      />
    </div>
  </div>
</template>
