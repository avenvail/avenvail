<script setup lang="ts">
export interface ZiplineRequest {
  exportId: string
  userId: string
  storage: {
    type: 'local' | 's3'
    root: string
    path: string
    endpoint: string
    region: string
    bucket: string
    prefix: string
    forcePathStyle: boolean
    accessKey: string
    secretKey: string
  }
  visibility: ZiplineVisibility
  hostnames: string[]
  filesRoute: string
  urlsRoute: string
  extensionless: boolean
  importViews: boolean
  shortUrls: boolean
}

const props = defineProps<{ roots: string[] }>()
const model = defineModel<ZiplineRequest | null>({ required: true })
const emit = defineEmits<{ user: [name: string] }>()
const { t } = useI18n()

const file = ref<File | null>(null)
const summary = ref<ZiplineExportSummary | null>(null)
const reading = ref(false)
const readError = ref<string | null>(null)

const storageType = ref<'local' | 's3'>(props.roots.length > 0 ? 'local' : 's3')
const root = ref(props.roots[0] ?? '')
const localPath = ref('')
const endpoint = ref('')
const region = ref('auto')
const bucket = ref('')
const prefix = ref('')
const forcePathStyle = ref(false)
const accessKey = ref('')
const secretKey = ref('')
const userId = ref('')
const visibility = ref<ZiplineVisibility>('links')
const hostnames = ref<string[]>([])
const filesRoute = ref('/u')
const urlsRoute = ref('/go')
const extensionless = ref(false)
const importViews = ref(true)
const shortUrls = ref(true)

watch(file, async (value) => {
  summary.value = null
  readError.value = null
  if (!value) return
  reading.value = true
  try {
    const result = await api<ZiplineExportSummary>('/api/v1/imports/zipline/exports', {
      method: 'POST',
      body: value,
      headers: { 'Content-Type': 'application/json' },
    })
    summary.value = result
    userId.value = [...result.users].sort((a, b) => b.files - a.files)[0]?.id ?? ''
    hostnames.value = [...result.domains]
    filesRoute.value = result.filesRoute
    urlsRoute.value = result.urlsRoute
    extensionless.value = result.extensionless
  }
  catch (e) {
    readError.value = problemMessage(e)
  }
  finally {
    reading.value = false
  }
})

const userItems = computed(() => (summary.value?.users ?? []).map(u => ({
  value: u.id,
  label: t('imports.zipline.userItem', { name: u.username, files: u.files, size: formatBytes(u.bytes) }, u.files),
})))
const storageItems = computed(() => [
  { value: 'local', label: t('imports.zipline.storageLocal'), description: t('imports.zipline.storageLocalHelp'), disabled: props.roots.length === 0 },
  { value: 's3', label: t('imports.zipline.storageS3'), description: t('imports.zipline.storageS3Help') },
])
const visibilityItems = computed(() => [
  { value: 'links', label: t('imports.zipline.visibilityLinks'), description: t('imports.zipline.visibilityLinksHelp') },
  { value: 'shares', label: t('imports.zipline.visibilityShares'), description: t('imports.zipline.visibilitySharesHelp') },
  { value: 'private', label: t('imports.zipline.visibilityPrivate'), description: t('imports.zipline.visibilityPrivateHelp') },
])
const rootItems = computed(() => props.roots.map(r => ({ label: r, value: r })))

watchEffect(() => {
  const user = summary.value?.users.find(u => u.id === userId.value)
  if (user) emit('user', user.username)
  const storageReady = storageType.value === 'local'
    ? !!root.value
    : !!endpoint.value.trim() && !!bucket.value.trim() && !!accessKey.value.trim() && !!secretKey.value.trim()
  model.value = summary.value && user && storageReady && (visibility.value !== 'links' || hostnames.value.length > 0)
    ? {
        exportId: summary.value.exportId,
        userId: user.id,
        storage: {
          type: storageType.value,
          root: root.value,
          path: localPath.value.trim(),
          endpoint: endpoint.value.trim(),
          region: region.value.trim(),
          bucket: bucket.value.trim(),
          prefix: prefix.value.trim(),
          forcePathStyle: forcePathStyle.value,
          accessKey: accessKey.value.trim(),
          secretKey: secretKey.value.trim(),
        },
        visibility: visibility.value,
        hostnames: hostnames.value,
        filesRoute: filesRoute.value.trim(),
        urlsRoute: urlsRoute.value.trim(),
        extensionless: extensionless.value,
        importViews: importViews.value,
        shortUrls: visibility.value === 'links' && shortUrls.value,
      }
    : null
})
</script>

<template>
  <div class="space-y-6" data-testid="zipline-form">
    <UFormField :label="t('imports.zipline.exportLabel')" :help="t('imports.zipline.exportHelp')" name="export" required>
      <UFileUpload
        v-model="file"
        accept="application/json,.json"
        :label="t('imports.zipline.exportDrop')"
        icon="i-lucide-file-json"
        layout="list"
        class="w-full"
        data-testid="zipline-export"
      />
    </UFormField>
    <p v-if="reading" class="flex items-center gap-2 text-muted">
      <UIcon name="i-lucide-loader" class="size-4 animate-spin" />
      {{ t('imports.zipline.reading') }}
    </p>
    <UAlert v-if="readError" color="error" variant="subtle" icon="i-lucide-circle-alert" :description="readError" data-testid="zipline-export-error" />

    <template v-if="summary">
      <UAlert color="neutral" variant="subtle" icon="i-lucide-file-check" :description="t('imports.zipline.exportRead', { version: summary.version, users: summary.users.length }, summary.users.length)" />

      <UFormField :label="t('imports.zipline.userLabel')" :help="t('imports.zipline.userHelp')" name="ziplineUser" required>
        <USelect v-model="userId" :items="userItems" class="w-full" data-testid="zipline-user" />
      </UFormField>

      <UFormField :label="t('imports.zipline.storageLabel')" name="storage">
        <URadioGroup v-model="storageType" :items="storageItems" variant="card" orientation="horizontal" :ui="{ fieldset: 'grid sm:grid-cols-2 gap-2' }" />
      </UFormField>
      <div v-if="storageType === 'local'" class="grid sm:grid-cols-2 gap-4">
        <UFormField :label="t('imports.rootLabel')" name="root">
          <USelect v-model="root" :items="rootItems" class="w-full" />
        </UFormField>
        <UFormField :label="t('imports.zipline.localPathLabel')" :help="t('imports.pathHelp')" name="localPath">
          <UInput v-model="localPath" :placeholder="t('imports.zipline.localPathPlaceholder')" class="w-full font-mono" autocomplete="off" spellcheck="false" data-testid="zipline-path" />
        </UFormField>
      </div>
      <div v-else class="grid sm:grid-cols-2 gap-4">
        <UFormField :label="t('imports.zipline.endpointLabel')" name="endpoint" class="sm:col-span-2" required>
          <UInput v-model="endpoint" placeholder="https://<account>.r2.cloudflarestorage.com" class="w-full font-mono" autocomplete="off" spellcheck="false" />
        </UFormField>
        <UFormField :label="t('imports.zipline.bucketLabel')" name="bucket" required>
          <UInput v-model="bucket" class="w-full font-mono" autocomplete="off" spellcheck="false" />
        </UFormField>
        <UFormField :label="t('imports.zipline.regionLabel')" name="region">
          <UInput v-model="region" class="w-full font-mono" autocomplete="off" spellcheck="false" />
        </UFormField>
        <UFormField :label="t('imports.zipline.prefixLabel')" :help="t('imports.zipline.prefixHelp')" name="prefix">
          <UInput v-model="prefix" class="w-full font-mono" autocomplete="off" spellcheck="false" />
        </UFormField>
        <UFormField name="pathStyle" class="self-end">
          <USwitch v-model="forcePathStyle" :label="t('imports.zipline.pathStyleLabel')" />
        </UFormField>
        <UFormField :label="t('imports.zipline.accessKeyLabel')" name="accessKey" required>
          <UInput v-model="accessKey" class="w-full font-mono" autocomplete="off" spellcheck="false" />
        </UFormField>
        <UFormField :label="t('imports.zipline.secretKeyLabel')" name="secretKey" required>
          <UInput v-model="secretKey" type="password" class="w-full font-mono" autocomplete="new-password" />
        </UFormField>
        <p class="sm:col-span-2 text-meta text-muted">
          {{ t('imports.zipline.keysHelp') }}
        </p>
      </div>

      <UFormField :label="t('imports.zipline.visibilityLabel')" name="visibility">
        <URadioGroup v-model="visibility" :items="visibilityItems" variant="card" data-testid="zipline-visibility" />
      </UFormField>
      <UAlert color="neutral" variant="subtle" icon="i-lucide-lock" :description="t('imports.zipline.privateNote')" />

      <template v-if="visibility === 'links'">
        <UFormField :label="t('imports.zipline.hostnamesLabel')" :help="t('imports.zipline.hostnamesHelp')" name="hostnames" required>
          <UInputTags v-model="hostnames" :placeholder="t('imports.zipline.hostnamesPlaceholder')" class="w-full" data-testid="zipline-hostnames" />
        </UFormField>
        <div class="grid sm:grid-cols-2 gap-4">
          <UFormField :label="t('imports.zipline.filesRouteLabel')" name="filesRoute">
            <UInput v-model="filesRoute" class="w-full font-mono" autocomplete="off" spellcheck="false" />
          </UFormField>
          <UFormField :label="t('imports.zipline.urlsRouteLabel')" name="urlsRoute">
            <UInput v-model="urlsRoute" class="w-full font-mono" autocomplete="off" spellcheck="false" />
          </UFormField>
        </div>
        <USwitch v-model="extensionless" :label="t('imports.zipline.extensionlessLabel')" />
        <UCheckbox v-model="shortUrls" :label="t('imports.zipline.shortUrlsLabel')" :description="t('imports.zipline.shortUrlsHelp')" />
      </template>
      <UCheckbox v-model="importViews" :label="t('imports.zipline.viewsLabel')" :description="t('imports.zipline.viewsHelp')" />
    </template>
  </div>
</template>
