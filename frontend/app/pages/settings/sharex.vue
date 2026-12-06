<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('sharex.title')" :description="t('sharex.intro')" />

		<div v-if="created" class="space-y-4">
			<TokenSecret :created="created" :info="info ?? null" />
			<div class="flex justify-end">
				<UButton color="neutral" variant="ghost" icon="i-lucide-rotate-ccw" @click="reset">
					{{ t('sharex.another') }}
				</UButton>
			</div>
		</div>

		<form v-else class="space-y-4" @submit.prevent="create">
			<UFormField :label="t('tokens.name')" name="name" :help="t('tokens.nameHelp')">
				<UInput v-model="name" required maxlength="100" class="w-full" />
			</UFormField>
			<UFormField :label="t('sharex.accessLabel')" name="access">
				<URadioGroup v-model="access" :items="accessItems" />
			</UFormField>
			<div class="flex flex-wrap gap-4">
				<UFormField v-if="access === 'link'" :label="t('sharex.linkExpiryLabel')" name="linkExpiry" :help="t('sharex.linkExpiryHelp')">
					<USelect v-model="linkExpiry" :items="linkExpiryItems" class="w-40" />
				</UFormField>
				<UFormField :label="t('sharex.tokenExpiryLabel')" name="tokenExpiry">
					<USelect v-model="tokenExpiry" :items="tokenExpiryItems" class="w-40" />
				</UFormField>
			</div>
			<UAlert v-if="error" color="error" variant="subtle" :title="error" icon="i-lucide-circle-alert" />
			<UButton type="submit" icon="i-lucide-key-round" :loading="creating">
				{{ t('sharex.create') }}
			</UButton>
		</form>

		<div class="space-y-2">
			<h3 class="text-subsection text-highlighted">
				{{ t('sharex.stepsTitle') }}
			</h3>
			<ol class="list-decimal ps-5 space-y-1 text-toned">
				<li v-for="(step, i) in steps" :key="i">
					{{ step }}
				</li>
			</ol>
			<i18n-t keypath="sharex.manage" tag="p" class="text-meta text-muted">
				<template #link>
					<NuxtLink to="/settings/tokens" class="text-primary underline">{{ t('sharex.manageLink') }}</NuxtLink>
				</template>
			</i18n-t>
		</div>
	</section>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const identity = useIdentityConfirmation()
const { data: info } = await useAsyncData('instance', () => Api.getInstance().then(r => r.data))

const name = ref('ShareX')
const access = ref<'link' | 'private'>('link')
const linkExpiry = ref<number | 'never'>('never')
const tokenExpiry = ref<number | 'never'>('never')
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<CreatedToken | null>(null)

const accessItems = computed(() => [
	{ value: 'link', label: t('sharex.access.link.label'), description: t('sharex.access.link.description') },
	{ value: 'private', label: t('sharex.access.private.label'), description: t('sharex.access.private.description') },
])

const linkExpiryItems = computed(() => [
	{ label: t('sharex.linkExpiry.never'), value: 'never' as const },
	...linkExpiryDays.map(d => ({ label: t('sharex.linkExpiry.days', d), value: d })),
])

const tokenExpiryItems = computed(() => [
	{ label: t('tokens.expiry.never'), value: 'never' as const },
	{ label: t('tokens.expiry.days30'), value: 30 },
	{ label: t('tokens.expiry.days90'), value: 90 },
	{ label: t('tokens.expiry.year'), value: 365 },
])

const steps = computed(() => [1, 2, 3, 4].map(n => t(`sharex.steps.${n}`)))

async function create() {
	error.value = null
	creating.value = true
	try {
		const link = access.value === 'link'
		const response = await identity.run(() => Api.createToken({
			body: {
				name: name.value,
				scopes: link ? shareXScopes : ['upload:create'],
				expiresInDays: tokenExpiry.value === 'never' ? null : tokenExpiry.value,
				linkExpiresInDays: link && linkExpiry.value !== 'never' ? linkExpiry.value : null,
			},
		}))
		if (response) created.value = response.data
	}
	catch (e) {
		error.value = problemMessage(e)
	}
	finally {
		creating.value = false
	}
}

function reset() {
	created.value = null
	error.value = null
}
</script>
