<template>
	<AccountMethodRow
		icon="i-lucide-smartphone"
		:title="t('twoFactor.title')"
		:description="t('twoFactor.description')"
		:status="status.enabled ? t('twoFactor.enabled') : t('twoFactor.disabledStatus')"
		:status-color="status.enabled ? 'success' : 'neutral'"
		testid="two-factor-row"
	>
		<template #actions>
			<UButton v-if="status.enabled" color="neutral" variant="outline" size="sm" @click="manageOpen = true">
				{{ t('twoFactor.manage') }}
			</UButton>
			<UButton v-else color="neutral" variant="outline" size="sm" :loading="busy && !setupOpen" @click="start">
				{{ t('twoFactor.enable') }}
			</UButton>
		</template>

		<UModal v-model:open="manageOpen" :title="t('twoFactor.manageTitle')" :description="t('twoFactor.on')">
			<template #body>
				<ul class="divide-y divide-default border border-default rounded-md">
					<li class="flex flex-wrap items-center gap-3 px-3 py-2.5">
						<div class="min-w-0 flex-1">
							<p class="text-highlighted">
								{{ t('twoFactor.recoveryCodes') }}
							</p>
							<p class="text-meta" :class="status.recoveryCodesLeft <= 3 ? 'text-warning' : 'text-muted'">
								{{ t('twoFactor.codesLeft', { n: status.recoveryCodesLeft }, status.recoveryCodesLeft) }}
							</p>
						</div>
						<UButton color="neutral" variant="outline" size="sm" @click="ask('regenerate')">
							{{ t('twoFactor.newCodes') }}
						</UButton>
					</li>
					<li class="flex flex-wrap items-center gap-3 px-3 py-2.5">
						<p class="min-w-0 flex-1 text-meta text-muted text-pretty">
							{{ t('twoFactor.turnOffSummary') }}
						</p>
						<UButton color="error" variant="outline" size="sm" @click="ask('disable')">
							{{ t('twoFactor.turnOff') }}
						</UButton>
					</li>
				</ul>
			</template>
		</UModal>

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
	</AccountMethodRow>
</template>

<script setup lang="ts">
import * as Api from '~/api/generated'

const { t } = useI18n()
const toast = useToast()
const notifyError = useErrorToast()
const identity = useIdentityConfirmation()

defineProps<{ status: Api.TwoFactorStatus }>()
const emit = defineEmits<{ changed: [] }>()

const setup = ref<{ sharedKey: string, uri: string } | null>(null)
const setupOpen = ref(false)
const manageOpen = ref(false)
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
		const started = await identity.run(() => Api.setupTwoFactor())
		if (!started) return
		setup.value = started.data
		setupOpen.value = true
	}
	catch (e) {
		notifyError(problemMessage(e))
	}
	finally {
		busy.value = false
	}
}

async function enable() {
	error.value = null
	busy.value = true
	try {
		const enabled = await identity.run(() => Api.enableTwoFactor({ body: { code: code.value } }))
		if (!enabled) return
		codes.value = enabled.data.codes
		setupOpen.value = false
		emit('changed')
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
	manageOpen.value = false
	confirmOpen.value = kind
}

async function confirm() {
	error.value = null
	busy.value = true
	try {
		if (confirmOpen.value === 'disable') {
			const disabled = await identity.run(() => Api.disableTwoFactor({ body: { code: code.value } }))
			if (!disabled) return
			toast.add({ title: t('twoFactor.disabled'), color: 'success', icon: 'i-lucide-check' })
		}
		else {
			const replaced = await identity.run(() => Api.replaceRecoveryCodes({ body: { code: code.value } }))
			if (!replaced) return
			codes.value = replaced.data.codes
		}
		confirmOpen.value = null
		emit('changed')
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
