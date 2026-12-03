<script setup lang="ts">
interface Status { enabled: boolean, recoveryCodesLeft: number, available: boolean }

const { t } = useI18n()
const toast = useToast()

const { data: status, refresh } = await useAsyncData('two-factor', () => api<Status>('/api/v1/account/two-factor'))

const setup = ref<{ sharedKey: string, uri: string } | null>(null)
const setupOpen = ref(false)
const confirmOpen = ref<'disable' | 'regenerate' | null>(null)
const codes = ref<string[] | null>(null)
const code = ref('')
const error = ref<string | null>(null)
const busy = ref(false)

async function start() {
  error.value = null
  code.value = ''
  busy.value = true
  try {
    setup.value = await api('/api/v1/account/two-factor/setup', { method: 'POST' })
    setupOpen.value = true
  }
  catch (e) {
    toast.add({ title: problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
  }
  finally {
    busy.value = false
  }
}

async function enable() {
  error.value = null
  busy.value = true
  try {
    codes.value = (await api<{ codes: string[] }>('/api/v1/account/two-factor/enable', { method: 'POST', body: { code: code.value } })).codes
    setupOpen.value = false
    await refresh()
  }
  catch (e) {
    error.value = problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

function ask(kind: 'disable' | 'regenerate') {
  error.value = null
  code.value = ''
  confirmOpen.value = kind
}

async function confirm() {
  error.value = null
  busy.value = true
  try {
    if (confirmOpen.value === 'disable') {
      await api('/api/v1/account/two-factor/disable', { method: 'POST', body: { code: code.value } })
      toast.add({ title: t('twoFactor.disabled'), color: 'success', icon: 'i-lucide-check' })
    }
    else {
      codes.value = (await api<{ codes: string[] }>('/api/v1/account/two-factor/recovery-codes', { method: 'POST', body: { code: code.value } })).codes
    }
    confirmOpen.value = null
    await refresh()
  }
  catch (e) {
    error.value = problemMessage(e)
  }
  finally {
    busy.value = false
  }
}

async function copyCodes() {
  try {
    await navigator.clipboard.writeText(codes.value!.join('\n'))
    toast.add({ title: t('twoFactor.codesCopied'), color: 'success', icon: 'i-lucide-check' })
  }
  catch {
    toast.add({ title: t('fileDetail.copyError'), color: 'warning', icon: 'i-lucide-clipboard-x' })
  }
}

function downloadCodes() {
  const blob = new Blob([`${t('twoFactor.fileHeading')}\n\n${codes.value!.join('\n')}\n`], { type: 'text/plain' })
  const a = document.createElement('a')
  a.href = URL.createObjectURL(blob)
  a.download = 'avenvail-recovery-codes.txt'
  a.click()
  URL.revokeObjectURL(a.href)
}
</script>

<template>
  <section v-if="status && (status.available || status.enabled)" class="space-y-4">
    <h2 class="text-subsection text-highlighted">
      {{ t('twoFactor.title') }}
    </h2>
    <div class="flex flex-wrap items-center gap-3 border border-default rounded-md px-3 py-2.5">
      <UIcon name="i-lucide-smartphone" class="size-4 shrink-0 text-muted" />
      <div class="min-w-0 flex-1">
        <p class="text-pretty">
          {{ status.enabled ? t('twoFactor.on') : t('twoFactor.off') }}
        </p>
        <p v-if="status.enabled" class="text-meta text-muted" :class="{ 'text-warning': status.recoveryCodesLeft <= 3 }">
          {{ t('twoFactor.codesLeft', { n: status.recoveryCodesLeft }, status.recoveryCodesLeft) }}
        </p>
      </div>
      <template v-if="status.enabled">
        <UButton color="neutral" variant="ghost" size="sm" @click="ask('regenerate')">
          {{ t('twoFactor.newCodes') }}
        </UButton>
        <UButton color="neutral" variant="outline" size="sm" @click="ask('disable')">
          {{ t('twoFactor.turnOff') }}
        </UButton>
      </template>
      <UButton v-else color="neutral" variant="outline" size="sm" :loading="busy && !setupOpen" @click="start">
        {{ t('twoFactor.setUp') }}
      </UButton>
    </div>

    <UModal v-model:open="setupOpen" :title="t('twoFactor.setupTitle')" :description="t('twoFactor.setupIntro')">
      <template #body>
        <form v-if="setup" id="two-factor-setup" class="space-y-4" @submit.prevent="enable">
          <div class="flex justify-center">
            <AccountQrCode :value="setup.uri" :label="t('twoFactor.qrLabel')" />
          </div>
          <UFormField :label="t('twoFactor.keyLabel')" :help="t('twoFactor.keyHelp')">
            <UInput :model-value="setup.sharedKey" readonly class="w-full" :ui="{ base: 'font-mono text-code' }" data-testid="two-factor-key" />
          </UFormField>
          <UFormField :label="t('login.code')" name="code" :error="error ?? undefined">
            <UInput v-model="code" inputmode="numeric" autocomplete="one-time-code" maxlength="7" required class="w-full" />
          </UFormField>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="setupOpen = false">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="two-factor-setup" :loading="busy" :disabled="!code.trim()">
            {{ t('twoFactor.turnOn') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal :open="!!confirmOpen" :title="confirmOpen === 'disable' ? t('twoFactor.turnOffTitle') : t('twoFactor.newCodesTitle')" @update:open="v => { if (!v) confirmOpen = null }">
      <template #body>
        <form id="two-factor-confirm" class="space-y-4" @submit.prevent="confirm">
          <p class="text-muted text-pretty">
            {{ confirmOpen === 'disable' ? t('twoFactor.turnOffHelp') : t('twoFactor.newCodesHelp') }}
          </p>
          <UFormField :label="t('twoFactor.codeOrRecovery')" name="code" :error="error ?? undefined">
            <UInput v-model="code" autocomplete="one-time-code" required class="w-full" autofocus />
          </UFormField>
        </form>
      </template>
      <template #footer>
        <div class="flex w-full justify-end gap-2">
          <UButton color="neutral" variant="ghost" @click="confirmOpen = null">
            {{ t('common.cancel') }}
          </UButton>
          <UButton type="submit" form="two-factor-confirm" :color="confirmOpen === 'disable' ? 'error' : 'primary'" :loading="busy" :disabled="!code.trim()">
            {{ confirmOpen === 'disable' ? t('twoFactor.turnOff') : t('twoFactor.newCodes') }}
          </UButton>
        </div>
      </template>
    </UModal>

    <UModal :open="!!codes" :title="t('twoFactor.codesTitle')" :description="t('twoFactor.codesIntro')" :dismissible="false" :close="false">
      <template #body>
        <ul class="grid grid-cols-2 gap-x-6 gap-y-1 font-mono text-code tabular-nums border border-default rounded-md px-4 py-3" data-testid="recovery-codes">
          <li v-for="c in codes" :key="c">
            {{ c }}
          </li>
        </ul>
      </template>
      <template #footer>
        <div class="flex w-full flex-wrap justify-between gap-2">
          <div class="flex gap-2">
            <UButton color="neutral" variant="outline" icon="i-lucide-copy" @click="copyCodes">
              {{ t('twoFactor.copy') }}
            </UButton>
            <UButton color="neutral" variant="outline" icon="i-lucide-download" @click="downloadCodes">
              {{ t('twoFactor.download') }}
            </UButton>
          </div>
          <UButton @click="codes = null">
            {{ t('twoFactor.saved') }}
          </UButton>
        </div>
      </template>
    </UModal>
  </section>
</template>
