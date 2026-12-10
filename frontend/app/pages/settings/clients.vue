<template>
	<section class="space-y-6">
		<AppSectionHeader :title="t('clients.title')" :description="t('clients.intro')" docs="/getting-started/other-clients" />

		<div v-if="created" class="space-y-4">
			<TokenSecret :created="created" :info="info ?? null" :initial-client="client" :initial-link="access === 'page' ? 'page' : 'file'" />
			<div class="flex justify-end">
				<UButton color="neutral" variant="ghost" icon="i-lucide-rotate-ccw" @click="reset">
					{{ t('sharex.another') }}
				</UButton>
			</div>
		</div>

		<form v-else class="space-y-4" @submit.prevent="create">
			<UFormField :label="t('clients.pick')" name="client">
				<USelect v-model="client" :items="clientItems" class="w-full sm:w-72" data-testid="client-select" />
			</UFormField>
			<UFormField :label="t('tokens.name')" name="name" :help="t('tokens.nameHelp')">
				<UInput v-model="name" required maxlength="100" class="w-full" />
			</UFormField>
			<UFormField :label="t('sharex.accessLabel')" name="access">
				<URadioGroup v-model="access" :items="accessItems" />
			</UFormField>
			<div class="flex flex-wrap gap-4">
				<UFormField v-if="access !== 'private'" :label="t('sharex.linkExpiryLabel')" name="linkExpiry" :help="t('sharex.linkExpiryHelp')">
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

		<div v-if="!created" class="space-y-2">
			<h3 class="text-subsection text-highlighted">
				{{ t('clients.stepsTitle', { name: t(`clients.${client}.name`) }) }}
			</h3>
			<ClientSteps :client="client" />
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

const client = ref<UploadClient>('sharex')
const clientItems = computed(() => uploadClients.map(c => ({ value: c.id, label: t(`clients.${c.id}.name`), icon: c.icon })))
const name = ref(t('clients.sharex.name'))
watch(client, (next, previous) => {
	if (name.value === t(`clients.${previous}.name`)) name.value = t(`clients.${next}.name`)
})
const access = ref<'file' | 'page' | 'private'>('file')
const linkExpiry = ref<number | 'never'>('never')
const tokenExpiry = ref<number | 'never'>('never')
const creating = ref(false)
const error = ref<string | null>(null)
const created = ref<CreatedToken | null>(null)

const accessItems = computed(() => [
	{ value: 'file', label: t('sharex.access.file.label'), description: t('sharex.access.file.description') },
	{ value: 'page', label: t('sharex.access.page.label'), description: t('sharex.access.page.description') },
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

async function create() {
	error.value = null
	creating.value = true
	try {
		const link = access.value !== 'private'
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
