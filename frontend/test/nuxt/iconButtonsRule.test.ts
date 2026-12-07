// @vitest-environment node
import { fileURLToPath } from 'node:url'
import { ESLint } from 'eslint'
import { describe, expect, it } from 'vitest'

const eslint = new ESLint({ cwd: fileURLToPath(new URL('../..', import.meta.url)) })

async function problems(template: string) {
	const [result] = await eslint.lintText(`<template>\n${template}\n</template>\n`, { filePath: 'app/components/Sample.vue' })
	return result!.messages.filter(m => m.ruleId === 'avenvail/icon-buttons').map(m => m.messageId)
}

describe('avenvail/icon-buttons', () => {
	it('flags a UButton that shows only an icon', async () => {
		expect(await problems('<UButton icon="i-lucide-x" aria-label="Close" />')).toEqual(['iconOnly'])
		expect(await problems('<u-button icon="i-lucide-x" aria-label="Close" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton leading-icon="i-lucide-x" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton :trailing-icon="icon" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton icon="i-lucide-x" label="" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton icon="i-lucide-x" :label="undefined" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton :icon="open ? \'i-lucide-chevron-up\' : \'i-lucide-chevron-down\'"><template #trailing><span /></template></UButton>')).toEqual(['iconOnly'])
	})

	it('flags a UButton whose only children are icons or hidden text', async () => {
		expect(await problems('<UButton icon="i-lucide-x"><UIcon name="i-lucide-x" /></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton icon="i-lucide-x"><span class="flex"><u-icon name="i-lucide-x" /></span></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton icon="i-lucide-x"><span /></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton icon="i-lucide-x"><span class="sr-only">Close</span></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton aria-label="Close"><UIcon name="i-lucide-x" /></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton><template #leading><UIcon name="i-lucide-x" /></template></UButton>')).toEqual(['iconOnly'])
		expect(await problems('<UButton><UIcon name="i-lucide-plus" />{{ label }}</UButton>')).toEqual([])
	})

	it('flags a label that is empty in some states', async () => {
		expect(await problems('<UButton icon="i-lucide-user" :label="collapsed ? undefined : name" />')).toEqual(['conditionalLabel'])
		expect(await problems('<UButton icon="i-lucide-user" :label="wide ? name : \'\'" />')).toEqual(['conditionalLabel'])
	})

	it('allows buttons with a label or visible text, and AppIconButton', async () => {
		expect(await problems('<UButton icon="i-lucide-plus" :label="label" />')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus" :label="a ? b : c" />')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus">Add</UButton>')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus">{{ label }}</UButton>')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus"><template #default><span class="truncate">{{ label }}</span></template></UButton>')).toEqual([])
		expect(await problems('<AppIconButton icon="i-lucide-x" label="Close" />')).toEqual([])
	})

	it('flags text hidden on small screens unless the button has an aria-label', async () => {
		expect(await problems('<UButton icon="i-lucide-plus"><span class="hidden sm:inline">Add</span></UButton>')).toEqual(['collapsingLabel'])
		expect(await problems('<UButton icon="i-lucide-plus"><span class="flex"><span class="hidden sm:inline">Add</span></span></UButton>')).toEqual(['collapsingLabel'])
		expect(await problems('<UButton icon="i-lucide-plus" :aria-label="t(\'add\')"><span class="hidden sm:inline">Add</span></UButton>')).toEqual([])
	})

	it('needs an aria-label and a tooltip on a native button that shows only an icon', async () => {
		expect(await problems('<button type="button" aria-label="Remove"><UIcon name="i-lucide-x" /></button>')).toEqual(['nativeIconOnly'])
		expect(await problems('<UTooltip text="Remove"><button type="button"><UIcon name="i-lucide-x" /></button></UTooltip>')).toEqual(['nativeIconOnly'])
		expect(await problems('<UTooltip text="Remove"><button type="button" aria-label="Remove"><UIcon name="i-lucide-x" /></button></UTooltip>')).toEqual([])
		expect(await problems('<button type="button"><UIcon name="i-lucide-folder" /><span>{{ name }}</span></button>')).toEqual([])
	})
})
