<script setup lang="ts">
interface Passkey { id: string, name: string, createdAt: string, backedUp: boolean }

const { t } = useI18n()
const toast = useToast()

const { data, refresh } = await useAsyncData('passkeys', () => api<{ items: Passkey[] }>('/api/v1/account/passkeys'))
const passkeys = computed(() => data.value?.items ?? [])
const supported = ref(false)
onMounted(() => {
  supported.value = passkeysSupported()
})

const nameOpen = ref(false)
const editing = ref<Passkey | null>(null)
const name = ref('')
const removing = ref<Passkey | null>(null)
const error = ref<string | null>(null)
const busy = ref(false)

function openAdd() {
  editing.value = null
  name.value = t('passkeys.defaultName')
  error.value = null
  nameOpen.value = true
}

function openRename(passkey: Passkey) {
  editing.value = passkey
  name.value = passkey.name
  error.value = null
  nameOpen.value = true
}

async function save() {
  error.value = null
  busy.value = true
  try {
    if (editing.value) {
      await api(`/api/v1/account/passkeys/${editing.value.id}`, { method: 'PATCH', body: { name: name.value } })
    }
    else {
      const options = await api<Record<string, unknown>>('/api/v1/account/passkeys/options', { method: 'POST' })
      const credential = await createPasskey(options)
      await api('/api/v1/account/passkeys', { method: 'POST', body: { credential, name: name.value } })
      toast.add({ title: t('passkeys.added'), color: 'success', icon: 'i-lucide-check' })
    }
    nameOpen.value = false
    await refresh()
  }
  catch (e) {
    if (!passkeyCanceled(e)) error.value = e instanceof DOMException ? t('passkeys.browserError') : problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

async function remove() {
  busy.value = true
  try {
    await api(`/api/v1/account/passkeys/${removing.value!.id}`, { method: 'DELETE' })
    removing.value = null
    await refresh()
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

function menu(passkey: Passkey) {
  return [[
    { label: t('passkeys.rename'), icon: 'i-lucide-pencil', onSelect: () => openRename(passkey) },
    { label: t('passkeys.remove'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { removing.value = passkey } },
  ]]
}
</script>

<template>
  <section class="space-y-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h2 class="text-subsection text-highlighted">
        {{ t('passkeys.title') }}
      </h2>
      <UButton v-if="supported" color="neutral" variant="outline" size="sm" icon="i-lucide-plus" @click="openAdd">
        {{ t('passkeys.add') }}
      </UButton>
    </div>
    <p class="text-muted text-pretty">
      {{ supported ? t('passkeys.intro') : t('passkeys.unsupported') }}
    </p>
    <ul v-if="passkeys.length" class="divide-y divide-default border border-default rounded-md" data-testid="passkey-list">
      <li v-for="p in passkeys" :key="p.id" class="flex items-center gap-3 px-3 py-2.5">
        <UIcon name="i-lucide-fingerprint" class="size-4 shrink-0 text-muted" />
        <div class="min-w-0 flex-1">
          <div class="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span class="font-medium text-highlighted truncate">{{ p.name }}</span>
            <UBadge v-if="p.backedUp" color="neutral" variant="outline" size="sm">
              {{ t('passkeys.synced') }}
            </UBadge>
          </div>
          <p class="text-meta text-muted">
            {{ t('passkeys.addedOn', { date: formatDate(p.createdAt) }) }}
          </p>
        </div>
        <UDropdownMenu :items="menu(p)" :content="{ align: 'end' }">
          <UButton icon="i-lucide-ellipsis-vertical" color="neutral" variant="ghost" size="sm" :aria-label="t('passkeys.actionsFor', { name: p.name })" />
        </UDropdownMenu>
      </li>
    </ul>

    <UModal v-model:open="nameOpen" :title="editing ? t('passkeys.renameTitle') : t('passkeys.addTitle')" :description="editing ? undefined : t('passkeys.addHelp')">
      <template #body>
        <form id="passkey-name" class="space-y-4" @submit.prevent="save">
          <UFormField :label="t('passkeys.name')" name="name" :error="error ?? undefined">
            <UInput v-model="name" maxlength="100" required class="w-full" autofocus />
          </UFormField>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="nameOpen = false">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="passkey-name" :loading="busy" :disabled="!name.trim()">
            {{ editing ? t('common.save') : t('passkeys.continue') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal :open="!!removing" :title="t('passkeys.removeTitle', { name: removing?.name ?? '' })" @update:open="v => { if (!v) removing = null }">
      <template #body>
        <p class="text-muted text-pretty">
          {{ t('passkeys.removeHelp') }}
        </p>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="removing = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton color="error" :loading="busy" @click="remove">
            {{ t('passkeys.remove') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
