export default defineAppConfig({
	ui: {
		colors: {
			primary: 'iris',
			secondary: 'indigo',
			neutral: 'zinc',
			success: 'emerald',
			info: 'blue',
			warning: 'amber',
			error: 'red',
		},
		icons: {
			loading: 'i-lucide-loader-circle',
			search: 'i-lucide-search',
			menu: 'i-lucide-menu',
		},
		button: {
			compoundVariants: [
				{ color: 'primary', variant: 'solid', class: 'hover:bg-(--t-primary-hover) active:bg-(--t-primary-hover)' },
				{ color: 'secondary', variant: 'solid', class: 'hover:bg-(--t-secondary-hover) active:bg-(--t-secondary-hover)' },
				{ color: 'success', variant: 'solid', class: 'hover:bg-(--t-success-hover) active:bg-(--t-success-hover)' },
				{ color: 'info', variant: 'solid', class: 'hover:bg-(--t-info-hover) active:bg-(--t-info-hover)' },
				{ color: 'warning', variant: 'solid', class: 'hover:bg-(--t-warning-hover) active:bg-(--t-warning-hover)' },
				{ color: 'error', variant: 'solid', class: 'hover:bg-(--t-error-hover) active:bg-(--t-error-hover)' },
			],
		},
		card: {
			slots: {
				root: 'rounded-lg',
				header: 'p-4 sm:px-5',
				body: 'p-4 sm:p-5',
				footer: 'p-4 sm:px-5',
			},
		},
		input: { variants: { variant: { outline: 'ring-control' } } },
		textarea: { variants: { variant: { outline: 'ring-control' } } },
		select: { variants: { variant: { outline: 'ring-control' } } },
		selectMenu: { variants: { variant: { outline: 'ring-control' } } },
		inputNumber: { variants: { variant: { outline: 'ring-control' } } },
		inputMenu: { variants: { variant: { outline: 'ring-control' } } },
		tooltip: { slots: { content: 'h-auto! min-h-6 max-w-80', text: 'whitespace-normal! overflow-visible! text-clip!' } },
		checkbox: { slots: { base: 'ring-control' } },
		radioGroup: { slots: { base: 'ring-control' } },
	},
})
