<template>
	<div ref="root">
		<UDropdownMenu
			:items="pickerItems"
			:content="{ align: 'start', sideOffset: 4 }"
			:ui="{ content: 'w-(--reka-dropdown-menu-trigger-width) min-w-64', itemDescription: 'text-pretty' }"
		>
			<UButton
				color="neutral"
				variant="outline"
				block
				:icon="section?.icon ?? 'i-lucide-layout-grid'"
				trailing-icon="i-lucide-chevrons-up-down"
				:label="section?.title ?? 'Choose a section'"
				aria-label="Documentation section"
				:ui="{ base: 'justify-start', label: 'flex-1 text-start', trailingIcon: 'text-dimmed' }"
			/>
		</UDropdownMenu>

		<UContentNavigation
			:key="collapsed ? route.path : section?.id ?? 'sections'"
			:navigation="items"
			:default-open="collapsed ? true : undefined"
			class="mt-5"
			:ui="{
				list: 'isolate -mx-2.5 -mt-1.5',
				listWithChildren: 'ms-3 border-s-0',
				itemWithChildren: 'flex flex-col data-[state=open]:mb-3',
				trigger: 'font-medium text-highlighted',
				link: 'min-h-8 py-1.5 items-start text-sm/5',
				linkLeadingIcon: 'size-4 mt-0.5',
				linkTitle: 'text-pretty',
				linkTrailingIcon: 'size-4 mt-0.5',
			}"
		/>
	</div>
</template>

<script setup lang="ts">
import type { ContentNavigationItem } from '@nuxt/content'
import type { DropdownMenuItem } from '@nuxt/ui'

const navigation = inject<Ref<ContentNavigationItem[] | undefined>>('navigation')
const route = useRoute()
const root = useTemplateRef<HTMLElement>('root')

const nav = computed(() => navigation?.value as NavItem[] | undefined)
const section = computed(() => sectionOf(route.path))

const pickerItems = computed<DropdownMenuItem[]>(() => docsSections.map(item => ({
	label: item.title,
	description: item.description,
	icon: item.icon,
	to: item.to,
	active: item.id === section.value?.id,
})))

const items = computed<NavItem[]>(() => section.value
	? sectionNavigation(section.value, nav.value, route.path)
	: docsSections.map(item => ({ title: item.title, path: item.to, icon: item.icon })))

const collapsed = computed(() => !!section.value && collapsesGroups(section.value, nav.value))

function revealActive() {
	const container = root.value
	if (!container) return
	let active: HTMLElement | undefined
	for (const link of container.querySelectorAll<HTMLAnchorElement>('a[href]')) {
		const current = link.getAttribute('href') === route.path
		link.toggleAttribute('aria-current', current)
		if (current) {
			link.setAttribute('aria-current', 'page')
			active = link
		}
	}
	if (!active) return
	const top = active.offsetTop - container.offsetTop
	if (top < container.scrollTop || top + active.offsetHeight > container.scrollTop + container.clientHeight)
		container.scrollTop = top - container.clientHeight / 3
}

onMounted(revealActive)
watch(() => route.path, () => nextTick(revealActive))
</script>
