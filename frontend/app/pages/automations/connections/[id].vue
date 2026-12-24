<template>
	<UDashboardPanel id="connection">
		<template #header>
			<UDashboardNavbar :ui="{ title: 'truncate' }">
				<template #leading>
					<UDashboardSidebarCollapse />
				</template>
				<template #title>
					<UBreadcrumb :items="breadcrumb" class="min-w-0" data-testid="connection-breadcrumb" />
				</template>
				<template v-if="item?.installed" #right>
					<UButton color="neutral" variant="outline" icon="i-lucide-plug-zap" :loading="busy" data-testid="connection-detail-test" @click="test">
						{{ t('connections.testConnection') }}
					</UButton>
					<UButton icon="i-lucide-pencil" data-testid="connection-detail-edit" @click="editOpen = true">
						{{ t('connections.edit') }}
					</UButton>
					<UDropdownMenu v-if="more.length" :items="more" :content="{ align: 'end' }">
						<AppIconButton icon="i-lucide-ellipsis" :label="t('connections.more', { name: item.name })" />
					</UDropdownMenu>
				</template>
			</UDashboardNavbar>
		</template>

		<template #body>
			<UAlert v-if="error" color="error" variant="subtle" :title="t('connections.loadError')" :description="problemMessage(error)" />
			<UEmpty v-else-if="!item" icon="i-lucide-plug" :title="t('connections.detail.missing')" class="py-16" />
			<div v-else class="max-w-4xl w-full space-y-8" data-testid="connection-detail">
				<nav class="flex gap-4 text-sm border-b border-default -mt-2" :aria-label="t('connections.detail.sections')">
					<a v-for="s in sections" :key="s.id" :href="`#${s.id}`" class="py-2 text-muted hover:text-highlighted">{{ s.label }}</a>
				</nav>

				<section id="configuration" class="space-y-3 scroll-mt-4" :aria-labelledby="'h-configuration'">
					<h2 id="h-configuration" class="text-highlighted font-semibold">
						{{ t('connections.detail.configuration') }}
					</h2>
					<dl class="grid sm:grid-cols-[12rem_1fr] gap-x-6 gap-y-2 text-sm">
						<dt class="text-muted">
							{{ t('connections.detail.service') }}
						</dt>
						<dd class="text-highlighted">
							{{ service?.name }} <span v-if="hosting" class="text-muted">· {{ t(`connections.hosting.${hosting}`) }}</span>
						</dd>
						<template v-for="s in settings" :key="s.key">
							<dt class="text-muted">
								{{ s.label }}
							</dt>
							<dd :class="[s.unset ? 'text-dimmed' : 'text-highlighted', { 'font-mono text-xs leading-5': s.mono }]" class="break-all">
								{{ s.text }}
							</dd>
						</template>
						<dt class="text-muted">
							{{ t('connections.timeout') }}
						</dt>
						<dd :class="item.timeoutSeconds ? 'text-highlighted' : 'text-dimmed'">
							{{ t('connections.seconds', { n: item.timeoutSeconds ?? type?.timeoutSeconds ?? 0 }) }}
						</dd>
						<dt class="text-muted">
							{{ t('connections.detail.lastTest') }}
						</dt>
						<dd data-testid="connection-detail-status">
							<template v-if="item.lastTest">
								<span class="inline-flex items-center gap-1.5">
									<UIcon :name="statusStyles[item.lastTest.status].icon" class="size-4" :class="statusStyles[item.lastTest.status].class" />
									{{ t(`connections.lastTest.${item.lastTest.status}`) }}
									<span class="text-muted">· <AppTime :value="item.lastTest.at" format="relative" /></span>
								</span>
								<ConnectionsConnectionChecks v-if="item.lastTest.checks" :checks="item.lastTest.checks" class="mt-2" />
							</template>
							<span v-else class="text-muted">{{ t('connections.notTested') }}</span>
						</dd>
					</dl>
					<ConnectionsHostedDisclosure v-if="transcribes" :key="item.revision" :connection-id="item.id" :what="t('transcription.recordings')" />
				</section>

				<section v-if="isAi" id="models" class="space-y-3 scroll-mt-4">
					<h2 class="text-highlighted font-semibold">
						{{ t('connections.detail.models') }}
					</h2>
					<ConnectionsModelCatalog :connection-id="item.id" />
				</section>

				<section v-if="managesModels" id="models" class="space-y-3 scroll-mt-4">
					<h2 class="text-highlighted font-semibold">
						{{ t('connections.detail.models') }}
					</h2>
					<TranscriptionModelManager :key="`${item.id}:${item.revision}`" :connection-id="item.id" />
				</section>

				<section v-if="isMailbox" id="mailbox" class="space-y-3 scroll-mt-4" data-testid="connection-mailbox">
					<h2 class="text-highlighted font-semibold">
						{{ t('automations.mail.title') }}
					</h2>
					<ConnectionsMailboxStatus :key="`${item.id}:${item.revision}`" :connection-id="item.id" :tested-at="item.lastTest?.at" />
				</section>

				<section id="usage" class="space-y-3 scroll-mt-4" data-testid="connection-usage">
					<h2 class="text-highlighted font-semibold">
						{{ t('connections.detail.usage') }}
					</h2>
					<div class="grid grid-cols-2 sm:grid-cols-4 gap-4 text-sm">
						<div>
							<p class="text-muted text-meta">
								{{ t('connections.detail.requestsToday') }}
							</p>
							<p class="text-highlighted tabular-nums text-lg">
								{{ compact(item.today?.requests ?? 0) }}<span v-if="item.limits.perDay" class="text-muted text-sm"> / {{ compact(item.limits.perDay) }}</span>
							</p>
						</div>
						<div v-if="isAi">
							<p class="text-muted text-meta">
								{{ t('connections.detail.tokensToday') }}
							</p>
							<p class="text-highlighted tabular-nums text-lg">
								{{ compact((item.today?.inputTokens ?? 0) + (item.today?.outputTokens ?? 0)) }}<span v-if="item.limits.tokensPerDay" class="text-muted text-sm"> / {{ compact(item.limits.tokensPerDay) }}</span>
							</p>
						</div>
						<div>
							<p class="text-muted text-meta">
								{{ t('connections.detail.requests14') }}
							</p>
							<p class="text-highlighted tabular-nums text-lg">
								{{ compact(totals.requests) }}
							</p>
						</div>
						<div v-if="isAi">
							<p class="text-muted text-meta">
								{{ t('connections.detail.tokens14') }}
							</p>
							<p class="text-highlighted tabular-nums text-lg">
								{{ compact(totals.tokens) }}
							</p>
						</div>
					</div>
					<ol v-if="usage.length" class="space-y-1 text-meta">
						<li v-for="u in usage.slice().reverse()" :key="u.day" class="grid grid-cols-[6rem_1fr_auto] items-center gap-3">
							<span class="text-muted">{{ formatDay(u.day) }}</span>
							<span class="h-1.5 rounded-full bg-elevated overflow-hidden" aria-hidden="true">
								<span class="block h-full bg-primary/70 rounded-full" :style="{ width: `${(u.requests / maxRequests) * 100}%` }" />
							</span>
							<span class="tabular-nums text-default">{{ t('connections.requests', u.requests) }}<template v-if="isAi"> · {{ t('connections.tokensShort', { n: compact(u.inputTokens + u.outputTokens) }) }}</template></span>
						</li>
					</ol>
					<p v-else class="text-sm text-muted">
						{{ t('connections.detail.noUsage') }}
					</p>
					<p v-if="totals.unknown" class="text-meta text-muted">
						{{ t('connections.detail.unknownTokens', totals.unknown) }}
					</p>
					<p class="text-meta text-muted">
						{{ dailyReset }}
					</p>
					<p class="text-meta text-muted">
						{{ t('connections.detail.limits', { perMinute: item.limits.perMinute ?? '–', perDay: item.limits.perDay ?? '–', concurrent: item.limits.concurrent ?? '–' }) }}
					</p>
				</section>

				<section id="workflows" class="space-y-3 scroll-mt-4" data-testid="connection-workflows">
					<h2 class="text-highlighted font-semibold">
						{{ t('connections.detail.workflows') }}
					</h2>
					<ul v-if="item.usedBy.length || inheriting.length" class="divide-y divide-default border border-default rounded-lg text-sm">
						<li v-for="w in item.usedBy" :key="w.workflowId" class="flex items-center gap-2 px-3 py-2">
							<UIcon name="i-lucide-workflow" class="size-4 text-muted" />
							<NuxtLink :to="`/automations/${w.workflowId}`" class="text-highlighted hover:underline flex-1 truncate">
								{{ w.name }}
							</NuxtLink>
							<span class="text-meta text-muted">{{ t('connections.published') }}</span>
							<span v-if="inheriting.some(i => i.workflowId === w.workflowId)" class="text-meta text-muted">· {{ t('connections.detail.followsDefault') }}</span>
						</li>
						<li v-for="w in inheriting.filter(i => !item!.usedBy.some(u => u.workflowId === i.workflowId))" :key="w.workflowId" class="flex items-center gap-2 px-3 py-2">
							<UIcon name="i-lucide-workflow" class="size-4 text-muted" />
							<NuxtLink :to="`/automations/${w.workflowId}`" class="text-highlighted hover:underline flex-1 truncate">
								{{ w.name }}
							</NuxtLink>
							<span class="text-meta text-muted">{{ w.published ? t('connections.published') : t('connections.draftOnly') }} · {{ t('connections.detail.followsDefault') }}</span>
						</li>
					</ul>
					<p v-else class="text-sm text-muted">
						{{ t('connections.detail.noWorkflows') }}
					</p>
				</section>
			</div>

			<ConnectionsConnectionDialog v-model:open="editOpen" :connection="item" @saved="load" />

			<AppConfirmDialog
				:open="deleting"
				:title="t('connections.deleteTitle', { name: item?.name ?? '' })"
				:description="item?.usedBy.length ? t('connections.deleteInUse', { workflows: item.usedBy.map(u => u.name).join(', ') }) : t('connections.deleteHelp')"
				:confirm-label="t('common.delete')"
				:busy="busy"
				:disabled="!!item?.usedBy.length"
				confirm-testid="connection-delete"
				@update:open="v => { if (!v) deleting = false }"
				@confirm="confirmDelete"
			/>
		</template>
	</UDashboardPanel>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

const route = useRoute()
const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const store = useConnections()
const { serviceOf, settingTitle, settingPlaceholder, choiceLabel, upsert, remove, canSendTest } = store
const id = computed(() => String(route.params.id))

const error = ref<unknown>(null)
const usage = ref<ConnectionUsage[]>([])
const inheriting = ref<AiInheritingWorkflow[]>([])
const editOpen = ref(false)
const deleting = ref(false)
const busy = ref(false)

const item = computed(() => store.byId.value.get(id.value) ?? null)
const service = computed(() => item.value ? serviceOf(item.value) : undefined)
const type = computed(() => item.value ? store.type(item.value.typeId) : undefined)
const isAi = computed(() => !!item.value?.provides.some(p => p.id === 'ai.chat'))
const transcribes = computed(() => !!item.value?.provides.some(p => p.id === 'transcription'))
const managesModels = computed(() => item.value?.typeId === 'avenvail.transcription.worker')
const isMailbox = computed(() => !!item.value?.provides.some(p => p.id === 'inbox'))
const hosting = computed(() => item.value ? hostingFor(item.value.endpoint, item.value.hosting) : null)
const breadcrumb = computed(() => [
	{ label: t('nav.connections'), to: '/automations/connections' },
	...(item.value ? [{ label: item.value.name, icon: service.value?.logo || 'i-lucide-plug', ui: { link: 'text-highlighted' } }] : []),
])

async function load() {
	try {
		const [, days] = await Promise.all([
			store.refresh(),
			Api.getConnectionUsage({ path: { id: id.value }, query: { days: 14 } }).then(r => r.data),
		])
		usage.value = days.items
		error.value = null
		if (isAi.value) inheriting.value = await inheritingWorkflows(id.value).catch(() => [])
	}
	catch (e) {
		error.value = e
	}
}

await load()

useHead({ title: () => item.value?.name ?? t('nav.connections') })

const statusStyles: Record<TestStatus, { icon: string, class: string }> = {
	passed: { icon: 'i-lucide-circle-check', class: 'text-success' },
	warning: { icon: 'i-lucide-triangle-alert', class: 'text-warning' },
	failed: { icon: 'i-lucide-circle-x', class: 'text-error' },
	unverified: { icon: 'i-lucide-circle-help', class: 'text-muted' },
}

const settings = computed(() => {
	const c = item.value
	const ty = type.value
	if (!c || !ty) return []
	return Object.entries(ty.settings.properties).map(([key, schema]) => {
		const value = c.settings[key]
		let text: string
		let unset = false
		if (isSecretValue(value)) {
			text = value.set ? t('connections.secretSaved') : t('connections.secretNotSet')
			unset = !value.set
		}
		else if ((value === null || value === undefined) && schema['x-type'] === 'boolean') {
			text = schema.default === true ? t('connections.on') : t('connections.off')
		}
		else if (value === null || value === undefined || value === '') {
			text = settingPlaceholder(c.typeId, key, schema) ?? t('connections.notSet')
			unset = true
		}
		else if (typeof value === 'boolean') {
			text = value ? t('connections.on') : t('connections.off')
		}
		else if (schema['x-choices']?.some(x => String(x.value) === String(value))) {
			text = choiceLabel(c.typeId, key, schema['x-choices'].find(x => String(x.value) === String(value))!)
		}
		else {
			text = String(value)
		}
		return { key, label: settingTitle(c.typeId, key, schema), text, unset, mono: typeof value === 'string' && /^https?:\/\//.test(value) }
	})
})

const totals = computed(() => usage.value.reduce((a, u) => ({ requests: a.requests + u.requests, tokens: a.tokens + u.inputTokens + u.outputTokens, unknown: a.unknown + u.unknownTokenRequests }), { requests: 0, tokens: 0, unknown: 0 }))
const dailyReset = computed(() => {
	const midnight = new Date((Math.floor(Date.now() / 86_400_000) + 1) * 86_400_000)
	const zone = accountTimeZone()
	const time = midnight.toLocaleTimeString(formatLocale(), { timeStyle: 'short', timeZone: zone })
	return time === midnight.toLocaleTimeString(formatLocale(), { timeStyle: 'short', timeZone: 'UTC' })
		? t('connections.detail.resetUtc')
		: t('connections.detail.reset', { time, zone })
})
const maxRequests = computed(() => Math.max(1, ...usage.value.map(u => u.requests)))

function compact(n: number) {
	return new Intl.NumberFormat(formatLocale(), { notation: 'compact', maximumFractionDigits: 1 }).format(n)
}

async function test() {
	if (!item.value) return
	busy.value = true
	try {
		const tested = (await Api.testConnection({ path: { id: item.value.id } })).data as ConnectionItem
		upsert(tested)
	}
	catch (e) {
		notifyError(t('connections.testError'), e)
	}
	finally {
		busy.value = false
	}
}

async function sendTest() {
	if (!item.value) return
	busy.value = true
	try {
		await Api.sendConnectionTest({ path: { id: item.value.id } })
		toast.add({ title: t('connections.sendTestDone', { name: item.value.name }), color: 'success', icon: 'i-lucide-send' })
	}
	catch (e) {
		notifyError(t('connections.sendTestError', { name: item.value.name }), e)
	}
	finally {
		busy.value = false
	}
}

async function confirmDelete() {
	if (!item.value) return
	busy.value = true
	try {
		await Api.deleteConnection({ path: { id: item.value.id } })
		remove(item.value.id)
		await navigateTo('/automations/connections')
	}
	catch (e) {
		notifyError(t('connections.deleteError'), e)
	}
	finally {
		busy.value = false
	}
}

const { demo } = useRuntimeConfig().public
const more = computed<DropdownMenuItem[][]>(() => demo
	? []
	: [
			...(item.value && canSendTest(item.value) ? [[{ label: t('connections.sendTest'), icon: 'i-lucide-send', onSelect: sendTest }]] : []),
			[{ label: t('common.delete'), icon: 'i-lucide-trash-2', color: 'error' as const, onSelect: () => { deleting.value = true } }],
		])

const sections = computed(() => [
	{ id: 'configuration', label: t('connections.detail.configuration') },
	...(isAi.value || managesModels.value ? [{ id: 'models', label: t('connections.detail.models') }] : []),
	...(isMailbox.value ? [{ id: 'mailbox', label: t('automations.mail.title') }] : []),
	{ id: 'usage', label: t('connections.detail.usage') },
	{ id: 'workflows', label: t('connections.detail.workflows') },
])
</script>
