<template>
	<div class="my-5 max-w-(--docs-prose-width) space-y-4">
		<section v-for="tool in tools" :id="tool.name" :key="tool.name" class="rounded-md border border-default px-4 py-3 space-y-3 scroll-mt-24">
			<div class="flex flex-wrap items-baseline gap-x-3 gap-y-1">
				<h3 class="font-mono text-base font-semibold text-highlighted">
					<a :href="`#${tool.name}`">{{ tool.name }}</a>
				</h3>
				<span class="text-sm text-muted">{{ effects[tool.effect] }}<template v-if="tool.reachesOutside"> · reaches outside the library</template></span>
			</div>
			<p class="text-sm text-default text-pretty">
				{{ tool.description }}
			</p>
			<p class="text-sm text-muted">
				Needs <code>{{ tool.scope }}</code>
			</p>
			<table v-if="inputs(tool).length" class="w-full text-sm">
				<thead>
					<tr class="text-left text-muted">
						<th class="py-1 pr-4 font-medium">
							Input
						</th>
						<th class="py-1 pr-4 font-medium">
							Type
						</th>
						<th class="py-1 font-medium">
							Description
						</th>
					</tr>
				</thead>
				<tbody>
					<tr v-for="input in inputs(tool)" :key="input.name" class="border-t border-default align-top">
						<td class="py-1.5 pr-4 font-mono whitespace-nowrap">
							{{ input.name }}<span v-if="input.required" class="text-muted"> (required)</span>
						</td>
						<td class="py-1.5 pr-4 text-muted whitespace-nowrap">
							{{ input.type }}
						</td>
						<td class="py-1.5 text-pretty">
							{{ input.description }}
						</td>
					</tr>
				</tbody>
			</table>
			<p v-else class="text-sm text-muted">
				No inputs.
			</p>
		</section>
	</div>
</template>

<script setup lang="ts">
import catalogue from '~~/public/mcp-tools.json'

interface Schema {
	type?: string | string[]
	format?: string
	description?: string
	items?: Schema
	properties?: Record<string, Schema>
	required?: string[]
}

interface Tool {
	name: string
	description: string
	scope: string
	effect: string
	reachesOutside: boolean
	inputSchema: Schema
}

const tools = (catalogue as { tools: Tool[] }).tools
const effects: Record<string, string> = { read: 'Read only', change: 'Changes the library', destructive: 'Destructive' }

function typeOf(schema: Schema): string {
	const types = (Array.isArray(schema.type) ? schema.type : [schema.type]).filter(t => t && t !== 'null')
	const type = types[0] ?? 'value'
	if (type === 'array') return `list of ${schema.items ? typeOf(schema.items) : 'values'}`
	if (schema.format === 'uuid') return 'id'
	return type
}

function inputs(tool: Tool) {
	const required = new Set(tool.inputSchema.required ?? [])
	return Object.entries(tool.inputSchema.properties ?? {}).map(([name, schema]) => ({
		name,
		type: typeOf(schema),
		required: required.has(name),
		description: schema.description ?? '',
	}))
}
</script>
