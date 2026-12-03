<script setup lang="ts">
const props = defineProps<{ file: FileDetail }>()

const { t } = useI18n()
const toast = useToast()
const { fields: definitions, refresh, loaded } = useFields()
onMounted(() => { if (!loaded.value) refresh().catch(() => {}) })

const drafts = ref<Record<string, FieldValue>>({})
const added = ref<string[]>([])
const busy = ref<string | null>(null)

function reset() {
  drafts.value = Object.fromEntries(props.file.fields.map(f => [f.fieldId, Array.isArray(f.value) ? [...f.value] : f.value]))
}
watch(() => props.file.id, () => {
  added.value = []
  reset()
}, { immediate: true })

const rows = computed(() => {
  const set = new Map(props.file.fields.map(f => [f.fieldId, f]))
  const shown = definitions.value.filter(d => set.has(d.id) || added.value.includes(d.id))
  const known = new Set(shown.map(d => d.id))
  const orphans = props.file.fields.filter(f => !known.has(f.fieldId))
  return [
    ...shown.map(d => ({ id: d.id, label: d.label, type: d.type, options: d.options, value: set.get(d.id) })),
    ...orphans.map(f => ({ id: f.fieldId, label: f.label, type: f.type, options: [] as string[], value: f })),
  ]
})

const addItems = computed(() => {
  const shown = new Set(rows.value.map(r => r.id))
  const available = definitions.value.filter(d => !shown.has(d.id))
  return [
    available.map(d => ({ label: d.label, icon: fieldTypeIcons[d.type], onSelect: () => { added.value = [...added.value, d.id] } })),
    [{ label: t('fileDetail.fields.manage'), icon: 'i-lucide-settings', to: '/settings/fields' }],
  ].filter(group => group.length)
})

async function save(fieldId: string) {
  const value = drafts.value[fieldId]
  const current = props.file.fields.find(f => f.fieldId === fieldId)?.value
  if (JSON.stringify(value ?? null) === JSON.stringify(current ?? null)) return
  busy.value = fieldId
  try {
    const updated = isEmptyFieldValue(value)
      ? await api<FileFieldValue[]>(`/api/v1/files/${props.file.id}/fields/${fieldId}`, { method: 'DELETE' })
      : await api<FileFieldValue[]>(`/api/v1/files/${props.file.id}/fields/${fieldId}`, { method: 'PUT', body: { value } })
    props.file.fields = updated
    const saved = updated.find(f => f.fieldId === fieldId)
    drafts.value[fieldId] = saved ? saved.value : null
  }
  catch (e) {
    toast.add({ title: t('fileDetail.fields.saveError'), description: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
    drafts.value[fieldId] = current ?? null
  }
  finally {
    busy.value = null
  }
}

async function clear(fieldId: string) {
  added.value = added.value.filter(id => id !== fieldId)
  if (!props.file.fields.some(f => f.fieldId === fieldId)) return
  drafts.value[fieldId] = null
  await save(fieldId)
}

function setAndSave(fieldId: string, value: FieldValue) {
  drafts.value[fieldId] = value
  save(fieldId)
}

function provenance(value: FileFieldValue | undefined) {
  const p = value?.provenance
  if (!p || p.source === 'user') return ''
  if (p.source === 'workflow') return t('fileDetail.fields.byWorkflow', { name: p.workflowName ?? t('fileDetail.fields.deletedWorkflow'), date: formatDate(p.at) })
  if (p.source === 'import') return t('fileDetail.fields.byImport', { date: formatDate(p.at) })
  return t('fileDetail.fields.byApi', { date: formatDate(p.at) })
}

function textOf(id: string) {
  const value = drafts.value[id]
  return typeof value === 'string' ? value : value === null || value === undefined ? '' : String(value)
}
</script>

<template>
  <section class="flex flex-col gap-2" data-testid="file-fields">
    <div class="flex items-center justify-between gap-2">
      <h3 class="font-semibold text-highlighted">
        {{ t('fileDetail.fields.title') }}
      </h3>
      <UDropdownMenu :items="addItems" :content="{ align: 'end' }">
        <UButton icon="i-lucide-plus" color="neutral" variant="outline" size="xs" data-testid="add-field">
          {{ t('fileDetail.fields.add') }}
        </UButton>
      </UDropdownMenu>
    </div>
    <p v-if="rows.length === 0" class="text-sm text-muted">
      {{ definitions.length ? t('fileDetail.fields.none') : t('fileDetail.fields.noneDefined') }}
    </p>
    <div v-for="row in rows" :key="row.id" class="space-y-1" :data-testid="`field-${row.id}`">
      <div class="flex items-center gap-1">
        <label :for="`field-input-${row.id}`" class="flex-1 min-w-0 truncate text-sm text-muted">{{ row.label }}</label>
        <UIcon v-if="busy === row.id" name="i-lucide-loader" class="size-3.5 animate-spin text-muted" />
        <UButton icon="i-lucide-x" size="xs" color="neutral" variant="ghost" :aria-label="t('fileDetail.fields.clear', { name: row.label })" @click="clear(row.id)" />
      </div>
      <USwitch v-if="row.type === 'boolean'" :id="`field-input-${row.id}`" :model-value="drafts[row.id] === true" @update:model-value="setAndSave(row.id, $event)" />
      <USelect v-else-if="row.type === 'choice'" :id="`field-input-${row.id}`" :model-value="(drafts[row.id] as string | null) ?? undefined" :items="row.options" class="w-full" @update:model-value="setAndSave(row.id, $event as string)" />
      <UInputTags v-else-if="row.type === 'list'" :id="`field-input-${row.id}`" :model-value="(drafts[row.id] as string[] | null) ?? []" :max="50" class="w-full" @update:model-value="setAndSave(row.id, $event as string[])" />
      <UInputNumber
        v-else-if="row.type === 'number'" :id="`field-input-${row.id}`" :model-value="(drafts[row.id] as number | null) ?? undefined"
        :format-options="{ maximumFractionDigits: 6 }" class="w-full" @update:model-value="drafts[row.id] = $event ?? null" @blur="save(row.id)"
      />
      <UInput v-else-if="row.type === 'date'" :id="`field-input-${row.id}`" :model-value="textOf(row.id)" @update:model-value="drafts[row.id] = $event" type="date" class="w-full" @change="save(row.id)" />
      <UTextarea v-else-if="row.type === 'long-text'" :id="`field-input-${row.id}`" :model-value="textOf(row.id)" @update:model-value="drafts[row.id] = $event" autoresize :maxrows="10" class="w-full" @blur="save(row.id)" />
      <UInput v-else :id="`field-input-${row.id}`" :model-value="textOf(row.id)" @update:model-value="drafts[row.id] = $event" :type="row.type === 'link' ? 'url' : 'text'" class="w-full" @blur="save(row.id)" @keydown.enter.prevent="save(row.id)" />
      <p v-if="provenance(row.value)" class="text-meta text-muted flex items-center gap-1">
        <UIcon :name="row.value?.provenance.source === 'workflow' ? 'i-lucide-workflow' : 'i-lucide-key-round'" class="size-3.5 shrink-0" />
        <span class="truncate">{{ provenance(row.value) }}</span>
      </p>
    </div>
  </section>
</template>
