<script setup lang="ts">
definePageMeta({ layout: false })

const { t } = useI18n()

const token = ref('')
const userName = ref<string | null>(null)
const invalid = ref(false)
const checking = ref(true)
const password = ref('')
const confirm = ref('')
const error = ref<string | null>(null)
const loading = ref(false)

onMounted(async () => {
  token.value = window.location.hash.slice(1)
  history.replaceState(history.state, '', window.location.pathname)
  try {
    userName.value = (await api<{ userName: string }>('/api/v1/account-setup/check', { method: 'POST', body: { token: token.value } })).userName
  }
  catch {
    invalid.value = true
  }
  finally {
    checking.value = false
  }
})

async function submit() {
  error.value = null
  if (password.value !== confirm.value) {
    error.value = t('password.mismatch')
    return
  }
  loading.value = true
  try {
    await api('/api/v1/account-setup', { method: 'POST', body: { token: token.value, password: password.value } })
    useState<Me | null>('me').value = await api<Me>('/api/v1/auth/me')
    await navigateTo('/')
  }
  catch (e) {
    error.value = problemMessage(e)
  }
  finally {
    loading.value = false
  }
}
</script>

<template>
  <main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
    <AppLogo wordmark class="mb-8" />
    <UCard class="w-full max-w-sm">
      <template #header>
        <h1 class="text-section text-highlighted">
          {{ userName ? t('join.title', { name: userName }) : t('join.titleGeneric') }}
        </h1>
      </template>
      <div v-if="checking" class="flex justify-center py-6">
        <UIcon name="i-lucide-loader-circle" class="size-5 animate-spin text-muted" :aria-label="t('join.checking')" />
      </div>
      <div v-else-if="invalid" class="space-y-4">
        <UAlert color="warning" variant="subtle" icon="i-lucide-link-2-off" :title="t('join.invalidTitle')" :description="t('join.invalidHelp')" />
        <UButton to="/login" color="neutral" variant="outline" block>
          {{ t('join.signIn') }}
        </UButton>
      </div>
      <form v-else class="space-y-4" @submit.prevent="submit">
        <p class="text-muted">
          {{ t('join.intro') }}
        </p>
        <input type="text" name="username" autocomplete="username" :value="userName" hidden>
        <UFormField :label="t('password.new')" name="password" :help="t('password.newHelp')">
          <UInput v-model="password" type="password" autocomplete="new-password" required minlength="12" class="w-full" autofocus />
        </UFormField>
        <UFormField :label="t('password.confirm')" name="confirm">
          <UInput v-model="confirm" type="password" autocomplete="new-password" required class="w-full" />
        </UFormField>
        <UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
        <UButton type="submit" block :loading="loading">
          {{ t('join.submit') }}
        </UButton>
      </form>
    </UCard>
  </main>
</template>
