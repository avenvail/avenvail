<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

const props = defineProps<{ id?: string, schema: SettingSchema, path: string, placeholder?: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const { tags, refresh, loaded } = useTags()
if (!loaded.value) refresh().catch(() => {})

const namesKey = computed(() => props.schema['x-editor-with']?.[0])
const namesSchema = computed(() => namesKey.value ? ctx.value.node?.settings.properties?.[namesKey.value] : undefined)
const names = computed(() => namesKey.value ? ctx.value.settings[namesKey.value] : undefined)
const boundNames = computed(() => isRefBinding(names.value) ? names.value.ref : '')
const literalNames = computed(() => Array.isArray(names.value) ? names.value as string[] : [])
const ids = computed(() => Array.isArray(model.value) ? (model.value as { id?: string }[]).map(v => v?.id).filter((v): v is string => !!v) : [])
const max = computed(() => props.schema.maxItems ?? 20)

const items = computed(() => [
  ...tags.value.map(tag => ({ label: tag.name, value: `id:${tag.id}`, icon: 'i-lucide-tag' })),
  ...literalNames.value.map(name => ({ label: name, value: `name:${name}`, icon: 'i-lucide-tag', suffix: t('automations.values.newTag') })),
])

const selected = computed({
  get: () => [...ids.value.map(id => `id:${id}`), ...literalNames.value.map(n => `name:${n}`)],
  set: (values: string[]) => {
    const nextIds = values.filter(v => v.startsWith('id:')).map(v => ({ id: v.slice(3) }))
    const nextNames = values.filter(v => v.startsWith('name:')).map(v => v.slice(5))
    model.value = nextIds.length ? nextIds : undefined
    if (namesKey.value && !boundNames.value) ctx.value.update(namesKey.value, nextNames.length ? nextNames : undefined)
  },
})

const search = ref('')

function create(text: string) {
  search.value = ''
  const name = text.trim()
  if (!name) return
  const existing = tags.value.find(tag => tag.name.toLowerCase() === name.toLowerCase())
  const value = existing ? `id:${existing.id}` : `name:${name}`
  if (!selected.value.includes(value)) selected.value = [...selected.value, value]
}

const canBind = computed(() => !!namesSchema.value?.['x-bindable'] && ctx.value.bindable && !ctx.value.readonly)

function bind(path: string) {
  if (namesKey.value) ctx.value.update(namesKey.value, path ? { ref: path } : undefined)
}

const picker = ref<{ open: () => void } | null>(null)
const binding = ref(false)
function startBinding() {
  binding.value = true
  nextTick(() => picker.value?.open())
}
</script>

<template>
  <div class="space-y-2">
    <UInputMenu
      :id="id"
      v-model="selected"
      v-model:search-term="search"
      :items="items"
      value-key="value"
      multiple
      :create-item="{ position: 'bottom', when: 'always' }"
      :placeholder="selected.length ? undefined : (placeholder ?? t('automations.values.chooseOrCreateTags'))"
      :disabled="ctx.readonly || selected.length >= max"
      class="w-full"
      data-testid="tags-editor"
      @create="create"
    >
      <template #item-trailing="{ item }">
        <span v-if="(item as { suffix?: string }).suffix" class="text-meta text-dimmed">{{ (item as { suffix?: string }).suffix }}</span>
      </template>
    </UInputMenu>
    <div v-if="boundNames || binding" class="flex items-center gap-1.5">
      <div class="flex-1 min-w-0">
        <AutomationsValueRef
          ref="picker"
          :model-value="boundNames"
          want="string-list"
          :choices="ctx.choices"
          :source-label="ctx.sourceLabel"
          :source-icon="ctx.sourceIcon"
          :disabled="ctx.readonly"
          :placeholder="t('automations.values.tagNamesFrom')"
          size="sm"
          @update:model-value="bind"
        />
      </div>
      <UButton icon="i-lucide-x" size="sm" color="neutral" variant="ghost" :aria-label="t('automations.values.removeTagNamesRef')" :disabled="ctx.readonly" @click="bind(''); binding = false" />
    </div>
    <UButton v-else-if="canBind" size="xs" color="neutral" variant="link" icon="i-lucide-braces" :label="t('automations.values.addTagNamesRef')" class="px-0" data-testid="tags-bind" @click="startBinding" />
  </div>
</template>
