<script setup lang="ts">
const { t } = useI18n()
const toast = useToast()
const { fields, refresh } = useFields()
const loadError = ref<unknown>(null)
const loaded = ref(false)

async function load() {
  try {
    await refresh()
    loadError.value = null
  }
  catch (e) {
    loadError.value = e
  }
  finally {
    loaded.value = true
  }
}
await load()

const typeItems = computed(() => fieldTypes.map(value => ({ value, label: t(`fields.types.${value}`), icon: fieldTypeIcons[value] })))

const editing = ref<FieldDefinition | null>(null)
const formOpen = ref(false)
const label = ref('')
const key = ref('')
const type = ref<FieldType>('text')
const choices = ref<string[]>([])
const searchable = ref(true)
const indexable = computed(() => searchableFieldTypes.includes(type.value))
const formError = ref<string | null>(null)
const incompatible = ref<number | null>(null)
const busy = ref(false)

function startCreate() {
  editing.value = null
  label.value = ''
  key.value = ''
  type.value = 'text'
  choices.value = []
  searchable.value = true
  formError.value = null
  incompatible.value = null
  formOpen.value = true
}

function startEdit(field: FieldDefinition) {
  editing.value = field
  label.value = field.label
  key.value = field.key
  type.value = field.type
  choices.value = [...field.options]
  searchable.value = field.searchable
  formError.value = null
  incompatible.value = null
  formOpen.value = true
}

async function submit(dropIncompatible = false) {
  busy.value = true
  formError.value = null
  const body = {
    label: label.value,
    key: key.value.trim() || undefined,
    type: type.value,
    options: type.value === 'choice' ? choices.value : [],
    searchable: searchable.value,
  }
  try {
    if (editing.value) {
      await api(`/api/v1/fields/${editing.value.id}`, { method: 'PATCH', body: { ...body, dropIncompatible } })
      toast.add({ title: t('fields.saved'), description: label.value.trim(), color: 'success', icon: 'i-lucide-check' })
    }
    else {
      await api('/api/v1/fields', { method: 'POST', body })
      toast.add({ title: t('fields.created'), description: label.value.trim(), color: 'success', icon: 'i-lucide-check' })
    }
    formOpen.value = false
    await load()
  }
  catch (e) {
    const problem = (e as { data?: Problem }).data
    if (problem?.code === 'field_values_incompatible') incompatible.value = Number(problem.args?.count ?? 0)
    else formError.value = problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

const deleting = ref<FieldDefinition | null>(null)
const deleteOpen = computed({
  get: () => !!deleting.value,
  set: (v) => { if (!v) deleting.value = null },
})

async function remove() {
  const field = deleting.value
  if (!field) return
  busy.value = true
  try {
    await api(`/api/v1/fields/${field.id}`, { method: 'DELETE' })
    toast.add({ title: t('fields.deleted'), description: field.label, color: 'success', icon: 'i-lucide-check' })
    deleting.value = null
    await load()
  }
  catch (e) {
    toast.add({ title: t('fields.deleteError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

function menu(field: FieldDefinition) {
  return [[
    { label: t('fields.edit'), icon: 'i-lucide-pencil', onSelect: () => startEdit(field) },
  ], [
    { label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { deleting.value = field } },
  ]]
}

watch(type, (value) => {
  incompatible.value = null
  if (!editing.value) searchable.value = value !== 'link'
})
</script>

<template>
  <section class="space-y-4">
    <AppSectionHeader :title="t('fields.title')" :description="t('fields.intro')">
      <template #description>
        {{ t('fields.intro') }}
        <AppDocsLink path="/library/fields" />
      </template>
      <UButton icon="i-lucide-plus" data-testid="new-field" @click="startCreate">
        {{ t('fields.new') }}
      </UButton>
    </AppSectionHeader>

    <UAlert v-if="loadError" color="error" variant="subtle" :title="t('fields.loadError')" :description="problemMessage(loadError)" />
    <UEmpty v-else-if="loaded && fields.length === 0" icon="i-lucide-text-cursor-input" :title="t('fields.emptyTitle')" :description="t('fields.emptyDescription')" />
    <ul v-else class="divide-y divide-default border border-default rounded-md" data-testid="field-list">
      <li v-for="field in fields" :key="field.id" class="flex items-center gap-3 px-3 py-2">
        <UIcon :name="fieldTypeIcons[field.type]" class="size-4 shrink-0 text-muted" />
        <div class="min-w-0">
          <p class="font-medium text-highlighted truncate">
            {{ field.label }}
          </p>
          <p class="text-meta text-muted truncate">
            {{ t(`fields.types.${field.type}`) }} · <code class="text-code">{{ field.key }}</code>
          </p>
        </div>
        <span class="ms-auto text-meta text-muted tabular-nums whitespace-nowrap">
          {{ t('fields.fileCount', { n: field.fileCount }, field.fileCount) }}
        </span>
        <UDropdownMenu :items="menu(field)" :content="{ align: 'end' }">
          <UButton icon="i-lucide-ellipsis-vertical" color="neutral" variant="ghost" size="sm" :aria-label="t('fields.actionsFor', { name: field.label })" />
        </UDropdownMenu>
      </li>
    </ul>

    <UModal v-model:open="formOpen" :title="editing ? t('fields.editTitle', { name: editing.label }) : t('fields.newTitle')">
      <template #body>
        <form id="field-form" class="space-y-3" @submit.prevent="submit()">
          <UFormField :label="t('fields.label')" required>
            <UInput v-model="label" autofocus maxlength="100" class="w-full" data-testid="field-label" />
          </UFormField>
          <UFormField :label="t('fields.key')" :help="t('fields.keyHelp')">
            <UInput v-model="key" maxlength="40" :placeholder="t('fields.keyPlaceholder')" class="w-full font-mono" />
          </UFormField>
          <UFormField :label="t('fields.type')">
            <USelect v-model="type" :items="typeItems" value-key="value" class="w-full" data-testid="field-type" />
          </UFormField>
          <UFormField v-if="type === 'choice'" :label="t('fields.choices')" :help="t('fields.choicesHelp')" required>
            <UInputTags v-model="choices" :max="50" class="w-full" data-testid="field-choices" />
          </UFormField>
          <UFormField v-if="indexable">
            <USwitch v-model="searchable" :label="t('fields.searchable')" :description="t('fields.searchableHelp')" data-testid="field-searchable" />
          </UFormField>
          <UAlert v-if="formError" color="error" variant="subtle" :title="formError" />
          <UAlert
            v-if="incompatible !== null" color="warning" variant="subtle" icon="i-lucide-triangle-alert"
            :title="t('fields.incompatibleTitle')" :description="t('fields.incompatible', { n: incompatible }, incompatible)"
            data-testid="field-incompatible"
          >
            <template #actions>
              <UButton size="xs" color="warning" variant="outline" :loading="busy" @click="submit(true)">
                {{ t('fields.clearAndSave', { n: incompatible }, incompatible) }}
              </UButton>
            </template>
          </UAlert>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="formOpen = false">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="field-form" :loading="busy" :disabled="!label.trim() || (type === 'choice' && !choices.length)">
            {{ editing ? t('common.save') : t('fields.create') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal v-model:open="deleteOpen" :title="deleting ? t('fields.deleteTitle', { name: deleting.label }) : ''">
      <template #body>
        <p class="text-sm text-muted">
          {{ t('fields.deleteHelp', { n: deleting?.fileCount ?? 0 }, deleting?.fileCount ?? 0) }}
        </p>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="deleting = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" :loading="busy" @click="remove">
            {{ t('fields.deleteConfirm') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
