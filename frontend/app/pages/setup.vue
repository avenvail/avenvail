<template>
	<main class="min-h-dvh flex flex-col items-center px-4 py-10 sm:py-16">
		<AppLogo wordmark class="mb-8" />

		<div class="w-full max-w-[30rem]">
			<div class="mb-3 flex items-center justify-between gap-4">
				<p class="text-meta text-muted tabular-nums">
					{{ t('setup.progress', { current: index + 1, total: steps.length }) }}
				</p>
				<ol class="flex gap-1" :aria-label="t('setup.progressLabel')">
					<li
						v-for="(s, i) in steps" :key="s"
						class="h-1 w-6 rounded-full"
						:class="i <= index ? 'bg-primary' : 'bg-accented'"
						:aria-current="i === index ? 'step' : undefined"
					>
						<span class="sr-only">{{ t(`setup.steps.${s}`) }}</span>
					</li>
				</ol>
			</div>

			<UCard :ui="{ body: 'space-y-5' }">
				<div class="space-y-1">
					<h1 ref="heading" tabindex="-1" class="text-section text-highlighted outline-none">
						{{ t(`setup.${step}.title`) }}
					</h1>
					<i18n-t v-if="step === 'account'" keypath="setup.account.intro" tag="p" class="text-muted">
						<template #file>
							<code class="text-code">bootstrap-secret</code>
						</template>
					</i18n-t>
					<p v-else class="text-muted">
						{{ t(`setup.${step}.intro`) }}
					</p>
				</div>

				<form v-if="step === 'account'" class="space-y-4" @submit.prevent="submit">
					<UFormField :label="t('setup.bootstrapSecret')" name="bootstrapSecret">
						<UInput v-model="bootstrapSecret" type="password" autocomplete="off" required class="w-full" autofocus />
					</UFormField>
					<UFormField :label="t('setup.userName')" name="userName">
						<UInput v-model="userName" autocomplete="username" required class="w-full" />
					</UFormField>
					<UFormField :label="t('setup.password')" name="password" :help="t('setup.passwordHelp')">
						<UInput v-model="password" type="password" autocomplete="new-password" required minlength="12" class="w-full" />
					</UFormField>
					<UFormField :label="t('setup.confirmPassword')" name="confirm">
						<UInput v-model="confirm" type="password" autocomplete="new-password" required class="w-full" />
					</UFormField>
					<UFormField :label="t('preferences.timeZone')" name="timeZone">
						<TimeZoneSelect v-model="timeZone" />
					</UFormField>
					<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
					<UAlert
						v-if="alreadyDone" color="info" variant="subtle" icon="i-lucide-info"
						:title="t('setup.alreadyDoneTitle')" :description="t('setup.alreadyDoneBody')"
						:actions="[{ label: t('setup.signIn'), to: '/login', color: 'neutral', variant: 'outline' }]"
					/>
					<UButton type="submit" block :loading="loading" :disabled="timeZone === undefined">
						{{ t('setup.submit') }}
					</UButton>
				</form>

				<template v-else-if="step === 'address'">
					<div class="rounded-md bg-elevated px-3 py-2">
						<p class="text-meta text-muted">
							{{ t('setup.address.linksStartWith') }}
						</p>
						<p class="font-mono text-code text-highlighted break-all">
							{{ info?.baseUrl ?? '…' }}
						</p>
					</div>
					<UAlert
						v-if="originMismatch" color="warning" variant="subtle" icon="i-lucide-triangle-alert"
						:title="t('setup.address.mismatchTitle')"
					>
						<template #description>
							<i18n-t keypath="setup.address.mismatchBody" tag="span">
								<template #current>
									<code class="text-code break-all">{{ origin }}</code>
								</template>
							</i18n-t>
						</template>
					</UAlert>
					<i18n-t keypath="setup.address.proxy" tag="p">
						<template #setting>
							<code class="text-code">Avenvail__BaseUrl</code>
						</template>
					</i18n-t>
					<ULink :to="docs('/self-hosting/reverse-proxy')" target="_blank" class="text-primary inline-flex items-center gap-1">
						{{ t('setup.address.docs') }}
						<UIcon name="i-lucide-external-link" class="size-3.5" />
					</ULink>
				</template>

				<StorageCheck v-else-if="step === 'storage'" :info="info" auto-test />

				<template v-else-if="step === 'sharex'">
					<TokenSecret v-if="shareX" :created="shareX" :info="info" />
					<template v-else>
						<UAlert v-if="tokenError" color="error" variant="subtle" :title="tokenError" icon="i-lucide-circle-alert" />
						<UButton icon="i-lucide-key-round" :loading="creatingToken" @click="createShareXToken">
							{{ t('setup.createSharexToken') }}
						</UButton>
					</template>
				</template>

				<ul v-else class="space-y-2">
					<li class="flex items-start gap-2">
						<UIcon name="i-lucide-circle-check" class="size-4 mt-1 shrink-0 text-success" />
						<span>{{ t('setup.finish.account', { name: userName }) }}</span>
					</li>
					<li class="flex items-start gap-2">
						<UIcon name="i-lucide-circle-check" class="size-4 mt-1 shrink-0 text-success" />
						<span class="min-w-0 break-all">{{ t('setup.finish.address', { url: info?.baseUrl ?? '…' }) }}</span>
					</li>
					<li class="flex items-start gap-2">
						<UIcon :name="shareX ? 'i-lucide-circle-check' : 'i-lucide-circle-minus'" class="size-4 mt-1 shrink-0" :class="shareX ? 'text-success' : 'text-muted'" />
						<i18n-t :keypath="shareX ? 'setup.finish.sharexDone' : 'setup.finish.sharexSkipped'" tag="span">
							<template #link>
								<NuxtLink to="/settings/clients" class="text-primary underline">
									{{ t('setup.manageLaterLink') }}
								</NuxtLink>
							</template>
						</i18n-t>
					</li>
					<li v-if="!ssoEnabled" class="flex items-start gap-2" data-testid="setup-sso">
						<UIcon name="i-lucide-key-round" class="size-4 mt-1 shrink-0 text-muted" />
						<i18n-t keypath="setup.finish.sso" tag="span">
							<template #link>
								<NuxtLink to="/settings/authentication" class="text-primary underline">
									{{ t('setup.finish.ssoLink') }}
								</NuxtLink>
							</template>
						</i18n-t>
					</li>
				</ul>

				<template v-if="step !== 'account'" #footer>
					<div class="flex items-center justify-between gap-2">
						<UButton
							v-if="index > 1"
							color="neutral" variant="ghost" icon="i-lucide-arrow-left"
							@click="go(steps[index - 1]!)"
						>
							{{ t('setup.back') }}
						</UButton>
						<span v-else />
						<div class="flex gap-2">
							<UButton v-if="step === 'sharex' && !shareX" color="neutral" variant="ghost" @click="go('finish')">
								{{ t('setup.skip') }}
							</UButton>
							<UButton v-if="step === 'finish'" to="/" trailing-icon="i-lucide-arrow-right">
								{{ t('setup.goToFiles') }}
							</UButton>
							<UButton v-else-if="step !== 'sharex' || shareX" trailing-icon="i-lucide-arrow-right" @click="go(steps[index + 1]!)">
								{{ t('setup.continue') }}
							</UButton>
						</div>
					</div>
				</template>
			</UCard>
		</div>
		<AccountConfirmIdentityDialog v-if="confirming" />
	</main>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

definePageMeta({ layout: false })

const { t } = useI18n()
const identity = useIdentityConfirmation()
const confirming = computed(() => !!identity.pending.value)
const timeZone = ref<string | null>()

const steps = ['account', 'address', 'storage', 'sharex', 'finish'] as const
type Step = typeof steps[number]

const step = ref<Step>('account')
const index = computed(() => steps.indexOf(step.value))
const heading = ref<HTMLElement | null>(null)

const bootstrapSecret = ref('')
const userName = ref('')
const password = ref('')
const confirm = ref('')
const error = ref<string | null>(null)
const alreadyDone = ref(false)
const loading = ref(false)
const info = ref<InstanceInfo | null>(null)
const shareX = ref<CreatedToken | null>(null)
const creatingToken = ref(false)
const tokenError = ref<string | null>(null)
const ssoEnabled = ref(false)

const origin = window.location.origin
const originMismatch = computed(() => {
	if (!info.value) return false
	try {
		return new URL(info.value.baseUrl).origin !== origin
	}
	catch {
		return false
	}
})

function go(next: Step) {
	step.value = next
	nextTick(() => heading.value?.focus())
}

async function submit() {
	if (timeZone.value === undefined) return
	error.value = null
	alreadyDone.value = false
	if (password.value !== confirm.value) {
		error.value = t('setup.passwordMismatch')
		return
	}
	loading.value = true
	try {
		await Api.completeSetup({
			body: { bootstrapSecret: bootstrapSecret.value.trim(), userName: userName.value, password: password.value, timeZone: timeZone.value },
		})
		useState<boolean | null>('setupRequired').value = false
		useState<Me | null>('me').value = (await Api.getMe()).data
		info.value = await Api.getInstance().then(r => r.data, () => null)
		ssoEnabled.value = await Api.getSignInOptions().then(r => !!r.data.sso, () => false)
		go('address')
	}
	catch (e) {
		if ((e as { statusCode?: number }).statusCode === 409) alreadyDone.value = true
		else error.value = problemMessage(e)
	}
	finally {
		loading.value = false
	}
}

async function createShareXToken() {
	tokenError.value = null
	creatingToken.value = true
	try {
		const response = await identity.run(() => Api.createToken({ body: { name: 'ShareX', scopes: shareXScopes } }))
		if (response) shareX.value = response.data
	}
	catch (e) {
		tokenError.value = problemMessage(e)
	}
	finally {
		creatingToken.value = false
	}
}

const docs = useDocs()
</script>
