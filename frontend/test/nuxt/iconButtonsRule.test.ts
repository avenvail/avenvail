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
	it('flags a UButton with only an icon', async () => {
		expect(await problems('<UButton icon="i-lucide-x" aria-label="Close" />')).toEqual(['iconOnly'])
		expect(await problems('<UButton :icon="open ? \'i-lucide-chevron-up\' : \'i-lucide-chevron-down\'"><template #trailing><span /></template></UButton>')).toEqual(['iconOnly'])
	})

	it('allows buttons with a label or text, and AppIconButton', async () => {
		expect(await problems('<UButton icon="i-lucide-plus" :label="label" />')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus">Add</UButton>')).toEqual([])
		expect(await problems('<UButton icon="i-lucide-plus">{{ label }}</UButton>')).toEqual([])
		expect(await problems('<AppIconButton icon="i-lucide-x" label="Close" />')).toEqual([])
	})

	it('flags text hidden on small screens unless the button has an aria-label', async () => {
		expect(await problems('<UButton icon="i-lucide-plus"><span class="hidden sm:inline">Add</span></UButton>')).toEqual(['collapsingLabel'])
		expect(await problems('<UButton icon="i-lucide-plus" aria-label="Add"><span class="hidden sm:inline">Add</span></UButton>')).toEqual([])
	})
})
