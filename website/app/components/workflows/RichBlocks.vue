<template>
	<div class="space-y-4">
		<template v-for="(block, i) in blocks" :key="i">
			<p v-if="block.type === 'p'">
				<WorkflowsRichText :content="block.content" />
			</p>
			<component :is="block.type" v-else class="space-y-2.5 ps-5" :class="block.type === 'ol' ? 'list-decimal' : 'list-disc marker:text-dimmed'">
				<li v-for="(item, j) in block.items" :key="j" class="ps-1">
					<WorkflowsRichText :content="item" />
				</li>
			</component>
		</template>
	</div>
</template>

<script setup lang="ts">
import type { Block } from '../../../workflows/library'

defineProps<{ blocks: Block[] }>()
</script>
