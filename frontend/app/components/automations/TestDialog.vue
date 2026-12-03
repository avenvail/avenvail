<script setup lang="ts">
const props = defineProps<{ needsTag: boolean, busy: boolean, external?: { processing: boolean, mutations: boolean } }>()
const open = defineModel<boolean>('open', { default: false })
const emit = defineEmits<{ start: [fileId: string, tagId: string | null, switches: { externalProcessing: boolean, externalMutations: boolean }] }>()

const { t, te } = useI18n()
const { tags, refresh: refreshTags, loaded: tagsLoaded } = useTags()

const allowProcessing = ref(false)
const allowMutations = ref(false)
const fileId = ref<string | undefined>()
const tagId = ref<string | undefined>()
const search = ref('')
const files = ref<FileItem[]>([])
const loading = ref(false)
const invalid = ref<string | null>(null)

async function find() {
  loading.value = true
  try {
    files.value = (await api<FilePage>('/api/v1/files', { query: { q: search.value || undefined, sort: hasSearchWords(search.value) ? 'best' : undefined, limit: 20 } })).items
    invalid.value = null
  }
  catch (e) {
    files.value = []
    const problems = (e as { data?: Problem })?.data?.args?.problems as SearchProblem[] | undefined
    invalid.value = problems?.length ? problems.map(p => te(`searchErrors.${p.code}`) ? t(`searchErrors.${p.code}`, p.args) : p.message).join(' ') : null
  }
  finally {
    loading.value = false
  }
}

let timer: ReturnType<typeof setTimeout> | null = null
watch(search, () => {
  if (timer) clearTimeout(timer)
  timer = setTimeout(find, 250)
})

watch(open, (value) => {
  if (!value) return
  allowProcessing.value = false
  allowMutations.value = false
  find()
  if (props.needsTag && !tagsLoaded.value) refreshTags().catch(() => {})
}, { immediate: true })

const fileItems = computed(() => files.value.map(f => ({ label: f.name, value: f.id, icon: fileIcon(f.mimeType) })))
const tagItems = computed(() => tags.value.map(tag => ({ label: tag.name, value: tag.id })))
const ready = computed(() => !!fileId.value && (!props.needsTag || !!tagId.value))
</script>

<template>
  <UModal v-model:open="open" :title="t('automations.test.title')" :description="t('automations.test.help')">
    <template #body>
      <form id="workflow-test" class="space-y-4" @submit.prevent="ready && emit('start', fileId!, tagId ?? null, { externalProcessing: allowProcessing, externalMutations: allowMutations })">
        <UFormField :label="t('automations.test.file')" required>
          <template #hint>
            <AppDocsLink path="/automations/testing" />
          </template>
          <USelectMenu
            v-model="fileId"
            v-model:search-term="search"
            :items="fileItems"
            value-key="value"
            :loading="loading"
            ignore-filter
            :placeholder="t('automations.test.chooseFile')"
            class="w-full"
            data-testid="test-file"
          >
            <template v-if="invalid" #empty>
              <span class="text-error">{{ invalid }}</span>
            </template>
          </USelectMenu>
        </UFormField>
        <UFormField v-if="needsTag" :label="t('automations.test.tag')" :help="t('automations.test.tagHelp')" required>
          <USelectMenu v-model="tagId" :items="tagItems" value-key="value" :placeholder="t('automations.values.chooseTag')" class="w-full" data-testid="test-tag" />
        </UFormField>
        <div v-if="external?.processing || external?.mutations" class="space-y-3 border-t border-default pt-4">
          <p class="text-sm text-muted">
            {{ t('automations.test.externalHelp') }}
          </p>
          <USwitch
            v-if="external.mutations"
            v-model="allowMutations"
            :label="t('automations.test.externalMutations')"
            :description="t('automations.test.externalMutationsHelp')"
            data-testid="test-external-mutations"
          />
          <USwitch
            v-if="external.processing"
            v-model="allowProcessing"
            :label="t('automations.test.externalProcessing')"
            :description="t('automations.test.externalProcessingHelp')"
            data-testid="test-external-processing"
          />
        </div>
      </form>
    </template>
    <template #footer>
      <div class="flex justify-end gap-2 w-full">
        <UButton color="neutral" variant="ghost" @click="open = false">
          {{ t('common.cancel') }}
        </UButton>
        <UButton type="submit" form="workflow-test" icon="i-lucide-flask-conical" :loading="busy" :disabled="!ready" data-testid="test-start">
          {{ t('automations.test.start') }}
        </UButton>
      </div>
    </template>
  </UModal>
</template>
