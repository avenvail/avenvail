<template>
	<UDropdownMenu :items="items" :content="{ align: 'center', collisionPadding: 12 }" :ui="{ content: collapsed ? 'w-48' : 'w-(--reka-dropdown-menu-trigger-width)' }">
		<AppIconButton v-if="collapsed" icon="i-lucide-circle-user-round" block square :label="t('userMenu.account')" class="data-[state=open]:bg-elevated" />
		<UButton
			v-else
			:label="me?.name"
			icon="i-lucide-circle-user-round"
			trailing-icon="i-lucide-chevrons-up-down"
			color="neutral"
			variant="ghost"
			block
			class="data-[state=open]:bg-elevated"
			:ui="{ trailingIcon: 'text-dimmed' }"
		/>
	</UDropdownMenu>
</template>

<script setup lang="ts">
import type { DropdownMenuItem } from '@nuxt/ui'
import * as Api from '~/api/generated'

defineProps<{ collapsed?: boolean }>()

const { t, locale, locales, setLocale } = useI18n()
const me = useState<Me | null>('me')
const colorMode = useColorMode()
const { demo } = useRuntimeConfig().public

async function logout() {
	const { data } = await Api.logout()
	me.value = null
	if ('caches' in window) await clearAllSharedItems().catch(() => {})
	if (data?.redirectUrl) await navigateTo(data.redirectUrl, { external: true })
	else await navigateTo('/login')
}

const modes = [
	{ value: 'system', icon: 'i-lucide-monitor' },
	{ value: 'light', icon: 'i-lucide-sun' },
	{ value: 'dark', icon: 'i-lucide-moon' },
] as const

const items = computed<DropdownMenuItem[][]>(() => [
	[{ type: 'label', label: me.value?.name ?? '', icon: 'i-lucide-user' }],
	[{
		label: t('userMenu.appearance'),
		icon: 'i-lucide-sun-moon',
		children: modes.map(m => ({
			label: t(`userMenu.theme.${m.value}`),
			icon: m.icon,
			type: 'checkbox' as const,
			checked: colorMode.preference === m.value,
			onSelect: (e: Event) => {
				e.preventDefault()
				colorMode.preference = m.value
			},
		})),
	}, ...(locales.value.length > 1
		? [{
				label: t('userMenu.language'),
				icon: 'i-lucide-languages',
				children: locales.value.map(l => ({
					label: l.name ?? l.code,
					type: 'checkbox' as const,
					checked: locale.value === l.code,
					onSelect: (e: Event) => {
						e.preventDefault()
						setLocale(l.code)
					},
				})),
			}]
		: [])],
	...(demo ? [] : [[{ label: t('userMenu.signOut'), icon: 'i-lucide-log-out', onSelect: logout }]]),
])
</script>
