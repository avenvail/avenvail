<script setup lang="ts">
definePageMeta({ layout: false })

const { t } = useI18n()
const route = useRoute()

const userName = ref('')
const password = ref('')
const error = ref<string | null>(typeof route.query.sso_error === 'string' ? translateProblem({ code: route.query.sso_error }) : null)
const loading = ref(false)
const { data: options } = await useAsyncData('sign-in-options', () => api<SignInOptions>('/api/v1/auth/options'))
const passwordLogin = computed(() => options.value?.passwordLogin ?? true)

async function submit() {
  error.value = null
  loading.value = true
  try {
    await api('/api/v1/auth/login', { method: 'POST', body: { userName: userName.value, password: password.value } })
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
          {{ t('login.title') }}
        </h1>
      </template>
      <div class="space-y-4">
        <UAlert v-if="error && !passwordLogin" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
        <template v-if="options?.sso">
          <UButton href="/api/v1/auth/sso/start" external block color="neutral" variant="outline" icon="i-lucide-key-round">
            {{ t('login.sso', { name: options.sso.name }) }}
          </UButton>
          <USeparator v-if="passwordLogin" :label="t('login.or')" />
        </template>
        <form v-if="passwordLogin" class="space-y-4" @submit.prevent="submit">
          <UFormField :label="t('login.userName')" name="userName">
            <UInput v-model="userName" autocomplete="username" required class="w-full" :autofocus="!options?.sso" />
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
