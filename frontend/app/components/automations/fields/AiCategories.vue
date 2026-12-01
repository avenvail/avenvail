<script setup lang="ts">
import type { FieldContext } from '../SettingField.vue'

interface Category { id: string, label: string, description?: string | null }

const props = defineProps<{ schema: SettingSchema, path: string }>()
const model = defineModel<unknown>()
const ctx = inject<ComputedRef<FieldContext>>('workflow-field')!
const { t } = useI18n()
const root = ref<HTMLElement | null>(null)
const catalogue = useWorkflowNodes()

const rows = computed(() => (Array.isArray(model.value) ? model.value : []) as Category[])
const max = computed(() => props.schema.maxItems ?? 50)
const provisional = useState<Set<string>>(`ai-categories:${ctx.value.stepId}`, () => new Set())
const allowNoMatch = computed(() => ctx.value.settings.allowNoMatch !== false)
const item = computed(() => props.schema.items as ObjectSchema | undefined)

function title(key: string, fallback: string) {
  const schema = item.value?.properties?.[key]
  return schema ? catalogue.settingTitle(ctx.value.node, [props.path.slice(1), key], schema) : fallback
}

function help(key: string) {
  const schema = item.value?.properties?.[key]
  return schema ? catalogue.settingDescription(ctx.value.node, [props.path.slice(1), key], schema) : ''
}

function slugOf(name: string) {
  const base = name.normalize('NFKD').replace(/[̀-ͯ]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 40)
  return base || 'category'
}

function uniqueId(name: string, except?: number) {
  const taken = new Set(rows.value.filter((_, i) => i !== except).map(r => r.id))
  const base = slugOf(name)
  let id = base
  for (let n = 2; taken.has(id); n++) id = `${base}-${n}`
  return id
}

function commit(next: Category[]) {
  model.value = next.length ? next : undefined
}

const validId = /^[a-z0-9][a-z0-9_-]*$/

watch(rows, (list) => {
  if (ctx.value.readonly || list.every(r => r.id && validId.test(r.id) && r.id.length <= 50)) return
  const fixed: Category[] = []
  const marked = new Set(provisional.value)
  for (const r of list) {
    if (r.id && validId.test(r.id) && r.id.length <= 50) {
      fixed.push(r)
      continue
    }
    const base = slugOf(r.label ?? '')
    let id = base
    for (let n = 2; [...list, ...fixed].some(o => o !== r && o.id === id); n++) id = `${base}-${n}`
    fixed.push({ ...r, id, label: r.label ?? '' })
    marked.add(id)
  }
  provisional.value = marked
  commit(fixed)
}, { immediate: true })

function add() {
  const id = uniqueId('')
  provisional.value = new Set(provisional.value).add(id)
  commit([...rows.value, { id, label: '' }])
  nextTick(() => root.value?.querySelector<HTMLInputElement>(`input[data-category-index="${rows.value.length - 1}"], [data-category-index="${rows.value.length - 1}"] input`)?.focus())
}

function rename(index: number, label: string) {
  const row = rows.value[index]!
  let id = row.id
  if (provisional.value.has(row.id)) {
    id = uniqueId(label, index)
    const next = new Set(provisional.value)
    next.delete(row.id)
    next.add(id)
    provisional.value = next
  }
  commit(rows.value.map((r, i) => i === index ? { ...r, id, label } : r))
}

function settle(index: number) {
  const row = rows.value[index]
  if (!row?.label?.trim() || !provisional.value.has(row.id)) return
  const next = new Set(provisional.value)
  next.delete(row.id)
  provisional.value = next
}

function describe(index: number, description: string) {
  commit(rows.value.map((r, i) => i === index ? { ...r, description: description || undefined } : r))
}

function remove(index: number) {
  commit(rows.value.filter((_, i) => i !== index))
}

function move(index: number, by: number) {
  const next = [...rows.value]
  const [row] = next.splice(index, 1)
  next.splice(index + by, 0, row!)
  commit(next)
}

function rowError(index: number) {
  return ctx.value.issues.find(i => i.severity === 'error' && i.path?.startsWith(`${props.path}/${index}`))?.message
}

const example = computed(() => rows.value.find(r => r.label?.trim()))
const reference = computed(() => `steps.${ctx.value.stepId}.category`)
</script>

<template>
  <div ref="root" class="space-y-3" data-testid="ai-categories">
    <ol v-if="rows.length" class="space-y-2">
      <li v-for="(row, i) in rows" :key="i" class="rounded-md ring ring-inset ring-default p-3 space-y-2" :data-testid="`category-${i}`">
        <div class="flex items-start gap-1.5">
          <UFormField :label="title('label', t('automations.ai.categories.name'))" :error="rowError(i)" size="sm" class="flex-1 min-w-0">
            <UInput
              :model-value="row.label"
              :data-category-index="i"
              :placeholder="t('automations.ai.categories.namePlaceholder')"
              :disabled="ctx.readonly"
              maxlength="100"
              size="sm"
              class="w-full"
              data-testid="category-name"
              @update:model-value="rename(i, String($event))"
              @blur="settle(i)"
            />
          </UFormField>
          <div v-if="!ctx.readonly" class="flex items-center pt-6">
            <UButton icon="i-lucide-arrow-up" size="xs" color="neutral" variant="ghost" :disabled="i === 0" :aria-label="t('automations.ai.categories.up')" @click="move(i, -1)" />
            <UButton icon="i-lucide-arrow-down" size="xs" color="neutral" variant="ghost" :disabled="i === rows.length - 1" :aria-label="t('automations.ai.categories.down')" @click="move(i, 1)" />
            <UButton icon="i-lucide-trash-2" size="xs" color="neutral" variant="ghost" :aria-label="t('automations.ai.categories.remove', { name: row.label || t('automations.ai.categories.untitled') })" data-testid="category-remove" @click="remove(i)" />
          </div>
        </div>
        <UFormField :label="title('description', t('automations.ai.categories.description'))" :help="i === 0 ? help('description') : undefined" size="sm">
          <UTextarea
            :model-value="row.description ?? ''"
            :rows="1"
            autoresize
            :disabled="ctx.readonly"
            maxlength="500"
            size="sm"
            class="w-full"
            data-testid="category-description"
            @update:model-value="describe(i, String($event))"
          />
        </UFormField>
      </li>
    </ol>
    <p v-else class="text-sm text-muted">
      {{ t('automations.ai.categories.empty') }}
    </p>
    <UButton
      v-if="!ctx.readonly && rows.length < max"
      icon="i-lucide-plus"
      size="sm"
      color="neutral"
      variant="outline"
      :label="t('automations.ai.categories.add')"
      data-testid="category-add"
      @click="add"
    />
    <div class="rounded-md bg-elevated/50 p-3 space-y-1.5 text-sm" data-testid="category-explain">
      <p class="text-default">
        {{ allowNoMatch ? t('automations.ai.categories.noMatchAllowed') : t('automations.ai.categories.noMatchOff') }}
      </p>
      <p v-if="example" class="text-muted">
        <i18n-t keypath="automations.ai.categories.example" scope="global">
          <template #name>
            <span class="text-highlighted">{{ example.label }}</span>
          </template>
          <template #id>
            <code class="font-mono text-xs text-highlighted">{{ example.id }}</code>
          </template>
          <template #ref>
            <code class="font-mono text-xs">{{ reference }}</code>
          </template>
        </i18n-t>
      </p>
    </div>
  </div>
</template>
