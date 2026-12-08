<template>
	<div ref="root">
		<UContentNavigation
			:key="group?.path ?? 'none'"
			:navigation="items"
			default-open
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

const navigation = inject<Ref<ContentNavigationItem[] | undefined>>('navigation')
const route = useRoute()
const root = useTemplateRef<HTMLElement>('root')

const items = computed(() => sidebarNavigation(navigation?.value as NavItem[] | undefined))
const group = computed(() => groupOf(route.path, items.value))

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
