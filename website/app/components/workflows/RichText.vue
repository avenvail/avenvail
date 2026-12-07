<template>
	<template v-for="(piece, i) in content" :key="i">
		<a v-if="piece.href" :href="piece.href" class="font-medium text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current"><RichPart :part="piece" /></a>
		<RichPart v-else :part="piece" />
	</template>
</template>

<script setup lang="ts">
import type { Inline } from '../../../workflows/library'

defineProps<{ content: Inline[] }>()

const RichPart = defineComponent({
	props: { part: { type: Object as PropType<Inline>, required: true } },
	setup(props) {
		return () => {
			let node: VNode | string = props.part.text
			if (props.part.code) node = h('code', { class: 'rounded bg-elevated px-1 py-0.5 font-mono text-[0.875em] text-highlighted' }, node)
			if (props.part.em) node = h('em', node)
			if (props.part.strong) node = h('strong', { class: 'font-semibold text-highlighted' }, node)
			return node
		}
	},
})
</script>
