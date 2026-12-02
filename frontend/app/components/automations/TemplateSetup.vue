<script setup lang="ts">
const props = defineProps<{ template: TemplateItem }>()
const choices = defineModel<Record<string, string | undefined>>('choices', { required: true })

const { t } = useI18n()
const connections = useConnections()
const folders = useFolders()
const tags = useTags()
const fields = useFields()

await Promise.all([
  connections.loaded.value ? null : connections.refresh(),
  folders.loaded.value ? null : folders.refresh(),
  tags.loaded.value ? null : tags.refresh(),
  fields.loaded.value ? null : fields.refresh(),
])

function existing(resource: TemplateResource) {
  const name = resource.name.toLowerCase()
  switch (resource.type) {
    case 'folder': return folders.folders.value.filter(f => f.parentId === null).find(f => f.name.toLowerCase() === name)?.id
    case 'tag': return tags.tags.value.find(tag => tag.name.toLowerCase() === name)?.id
    case 'field': return fields.fields.value.find(f => f.key === resource.fieldKey || (!resource.fieldKey && f.label.toLowerCase() === name))?.id
    default: {
      const fitting = connections.fitting(resource.capability ?? '', resource.capabilityVersion ?? 1, resource.features ?? [])
      return fitting.length === 1 ? fitting[0]!.id : undefined
    }
  }
}

watch(() => props.template, (template) => {
  choices.value = Object.fromEntries(template.resources.map(r => [r.key, existing(r) ?? (r.type === 'connection' ? undefined : TEMPLATE_CREATE)]))
}, { immediate: true })

function options(resource: TemplateResource) {
  const list = resource.type === 'folder'
    ? folders.folders.value.map(f => ({ value: f.id, label: folders.path(f.id).map(p => p.name).join(' / '), icon: 'i-lucide-folder' }))
    : resource.type === 'tag'
      ? tags.tags.value.map(tag => ({ value: tag.id, label: tag.name, icon: 'i-lucide-tag' }))
      : fields.fields.value.map(f => ({ value: f.id, label: f.label, icon: 'i-lucide-text-cursor-input' }))
  const fits = existing(resource) !== undefined
  return [
    ...(fits ? [] : [{ value: TEMPLATE_CREATE, label: t(`automations.templates.create.${resource.type}`, { name: resource.name }), icon: 'i-lucide-plus' }]),
    { value: TEMPLATE_NONE, label: t('automations.templates.leaveEmpty'), icon: 'i-lucide-circle-dashed' },
    ...list,
  ]
}

function help(resource: TemplateResource) {
  return t(`automations.templates.resourceHelp.${resource.type}`, {
    key: resource.fieldKey ?? '',
    type: resource.fieldType ? t(`fields.types.${resource.fieldType}`).toLowerCase() : '',
    capability: resource.capability ? connections.capabilityName(resource.capability, resource.capabilityVersion ?? 1) : '',
  })
}
</script>

<template>
  <div class="space-y-4" data-testid="template-resources">
    <UFormField
      v-for="resource in template.resources"
      :key="resource.key"
      :label="resource.name"
      :help="help(resource)"
      :name="resource.key"
    >
      <ConnectionsConnectionSelect
        v-if="resource.type === 'connection' && resource.capability"
        v-model="choices[resource.key]"
        :capability="resource.capability"
        :version="resource.capabilityVersion ?? 1"
        :features="resource.features ?? []"
        :data-testid="`template-resource-${resource.key}`"
      />
      <USelectMenu
        v-else-if="resource.type !== 'connection'"
        v-model="choices[resource.key]"
        :items="options(resource)"
        value-key="value"
        class="w-full"
        :data-testid="`template-resource-${resource.key}`"
      />
    </UFormField>
  </div>
</template>
