<script setup lang="ts">
definePageMeta({ layout: false })

const { t } = useI18n()

const userName = ref('')
const password = ref('')
const error = ref<string | null>(null)
const loading = ref(false)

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
      <form class="space-y-4" @submit.prevent="submit">
        <UFormField :label="t('login.userName')" name="userName">
          <UInput v-model="userName" autocomplete="username" required class="w-full" autofocus />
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
    </UCard>
  </main>
</template>
