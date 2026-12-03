<script setup lang="ts">
definePageMeta({ layout: false })

const { t } = useI18n()
const route = useRoute()

const userName = ref('')
const password = ref('')
const code = ref('')
const useRecovery = ref(false)
const step = ref<'password' | 'twoFactor'>('password')
const error = ref<string | null>(typeof route.query.sso_error === 'string' ? translateProblem({ code: route.query.sso_error }) : null)
const loading = ref(false)
const passkeyLoading = ref(false)
const canUsePasskey = ref(false)
const { data: options } = await useAsyncData('sign-in-options', () => api<SignInOptions>('/api/v1/auth/options'))
const passwordLogin = computed(() => options.value?.passwordLogin ?? true)

onMounted(() => {
  canUsePasskey.value = passkeysSupported()
})

async function finish() {
  useState<Me | null>('me').value = await api<Me>('/api/v1/auth/me')
  await navigateTo('/')
}

async function submit() {
  error.value = null
  loading.value = true
  try {
    const result = await api<{ twoFactorRequired: boolean } | undefined>('/api/v1/auth/login', { method: 'POST', body: { userName: userName.value, password: password.value } })
    if (result?.twoFactorRequired) {
      step.value = 'twoFactor'
      return
    }
    await finish()
  }
  catch (e) {
    error.value = problemMessage(e)
  }
  finally {
    loading.value = false
  }
}

async function submitCode() {
  error.value = null
  loading.value = true
  try {
    await api('/api/v1/auth/login/two-factor', {
      method: 'POST',
      body: useRecovery.value ? { recoveryCode: code.value } : { code: code.value },
    })
    await finish()
  }
  catch (e) {
    error.value = problemMessage(e)
    if ((e as { data?: Problem }).data?.code === 'two_factor_expired') backToPassword()
  }
  finally {
    loading.value = false
  }
}

function backToPassword() {
  step.value = 'password'
  code.value = ''
  password.value = ''
  useRecovery.value = false
}

async function signInWithPasskey() {
  error.value = null
  passkeyLoading.value = true
  try {
    const request = await api<Record<string, unknown>>('/api/v1/auth/passkey/options', { method: 'POST' })
    const credential = await getPasskey(request)
    await api('/api/v1/auth/passkey', { method: 'POST', body: { credential } })
    await finish()
  }
  catch (e) {
    if (!passkeyCanceled(e)) error.value = problemMessage(e)
  }
  finally {
    passkeyLoading.value = false
  }
}
</script>

<template>
  <main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
    <AppLogo wordmark class="mb-8" />
    <UCard class="w-full max-w-sm">
      <template #header>
        <h1 class="text-section text-highlighted">
          {{ step === 'twoFactor' ? t('login.twoFactorTitle') : t('login.title') }}
        </h1>
      </template>
      <form v-if="step === 'twoFactor'" class="space-y-4" @submit.prevent="submitCode">
        <p class="text-muted text-pretty">
          {{ useRecovery ? t('login.recoveryIntro') : t('login.twoFactorIntro') }}
        </p>
        <UFormField v-if="useRecovery" :label="t('login.recoveryCode')" name="recoveryCode">
          <UInput v-model="code" autocomplete="off" autocapitalize="characters" required class="w-full" autofocus />
        </UFormField>
        <UFormField v-else :label="t('login.code')" name="code">
          <UInput v-model="code" inputmode="numeric" autocomplete="one-time-code" pattern="[0-9 ]*" maxlength="7" required class="w-full" autofocus />
        </UFormField>
        <UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
        <UButton type="submit" block :loading="loading">
          {{ t('login.verify') }}
        </UButton>
        <div class="flex flex-wrap justify-between gap-2">
          <UButton color="neutral" variant="link" class="px-0" @click="useRecovery = !useRecovery; code = ''">
            {{ useRecovery ? t('login.useCode') : t('login.useRecovery') }}
          </UButton>
          <UButton color="neutral" variant="link" class="px-0" @click="backToPassword">
            {{ t('login.back') }}
          </UButton>
        </div>
      </form>
      <div v-else class="space-y-4">
        <UAlert v-if="error && !passwordLogin" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
        <div v-if="options?.sso || canUsePasskey" class="space-y-2">
          <UButton v-if="options?.sso" href="/api/v1/auth/sso/start" external block color="neutral" variant="outline" icon="i-lucide-key-round">
            {{ t('login.sso', { name: options.sso.name }) }}
          </UButton>
          <UButton v-if="canUsePasskey" block color="neutral" variant="outline" icon="i-lucide-fingerprint" :loading="passkeyLoading" @click="signInWithPasskey">
            {{ t('login.passkey') }}
          </UButton>
        </div>
        <USeparator v-if="passwordLogin && (options?.sso || canUsePasskey)" :label="t('login.or')" />
        <form v-if="passwordLogin" class="space-y-4" @submit.prevent="submit">
          <UFormField :label="t('login.userName')" name="userName">
            <UInput v-model="userName" autocomplete="username webauthn" required class="w-full" :autofocus="!options?.sso" />
          </UFormField>
          <UFormField :label="t('login.password')" name="password">
            <UInput v-model="password" type="password" autocomplete="current-password" required class="w-full" />
          </UFormField>
          <UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
          <UButton type="submit" block :loading="loading">
            {{ t('login.submit') }}
          </UButton>
          <i18n-t keypath="login.forgot" tag="p" class="text-meta text-muted text-pretty">
            <template #command>
              <code class="text-code">admin reset-password &lt;{{ t('login.resetArgument') }}&gt;</code>
            </template>
          </i18n-t>
        </form>
      </div>
    </UCard>
  </main>
</template>
