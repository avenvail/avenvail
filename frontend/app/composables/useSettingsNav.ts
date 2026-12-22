export interface SettingsLink {
	label: string
	icon: string
	to: string
}

export interface SettingsGroup {
	id: string
	label: string
	items: SettingsLink[]
}

export function useSettingsNav() {
	const { t } = useI18n()
	const me = useState<Me | null>('me')
	return computed<SettingsGroup[]>(() => [
		{
			id: 'personal',
			label: t('settingsGroups.personal'),
			items: [
				{ label: t('nav.preferences'), icon: 'i-lucide-sliders-horizontal', to: '/settings/preferences' },
				{ label: t('nav.security'), icon: 'i-lucide-lock', to: '/settings/security' },
				{ label: t('nav.linkPreviews'), icon: 'i-lucide-message-square-share', to: '/settings/link-previews' },
			],
		},
		{
			id: 'library',
			label: t('settingsGroups.library'),
			items: [
				{ label: t('nav.tags'), icon: 'i-lucide-tags', to: '/settings/tags' },
				{ label: t('nav.fields'), icon: 'i-lucide-text-cursor-input', to: '/settings/fields' },
			],
		},
		{
			id: 'access',
			label: t('settingsGroups.access'),
			items: [
				{ label: t('nav.sharex'), icon: 'i-lucide-camera', to: '/settings/clients' },
				{ label: t('nav.tokens'), icon: 'i-lucide-key-round', to: '/settings/tokens' },
				{ label: t('nav.assistants'), icon: 'i-lucide-bot', to: '/settings/assistants' },
			],
		},
		...(me.value?.role === 'admin'
			? [{
					id: 'instance',
					label: t('settingsGroups.instance'),
					items: [
						{ label: t('nav.users'), icon: 'i-lucide-users', to: '/settings/users' },
						{ label: t('nav.authentication'), icon: 'i-lucide-shield-check', to: '/settings/authentication' },
						{ label: t('nav.storage'), icon: 'i-lucide-hard-drive', to: '/settings/storage' },
						{ label: t('nav.processing'), icon: 'i-lucide-cpu', to: '/settings/processing' },
						{ label: t('nav.imports'), icon: 'i-lucide-import', to: '/settings/imports' },
						{ label: t('nav.watchedFolders'), icon: 'i-lucide-folder-sync', to: '/settings/watched-folders' },
						{ label: t('nav.operations'), icon: 'i-lucide-activity', to: '/settings/operations' },
					],
				}]
			: []),
		{
			id: 'about',
			label: t('settingsGroups.about'),
			items: [{ label: t('nav.about'), icon: 'i-lucide-info', to: '/settings/about' }],
		},
	])
}
