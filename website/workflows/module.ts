import { cpSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { defineNuxtModule } from '@nuxt/kit'
import { loadLibrary, relatedPages, shotProblem } from './library.ts'
import { featuredProblem, sortPages } from './order.ts'
import type { Shot, WorkflowPage } from './library.ts'

export const libraryRoot = resolve(import.meta.dirname, '../../workflow-library')
const stepsFile = resolve(import.meta.dirname, '../../docs-site/data/steps.json')

/** The pages the site shows: published ones, and drafts too when WORKFLOW_DRAFTS=1 (previews). */
export function workflowPages() {
	const { pages, problems } = loadLibrary(libraryRoot, JSON.parse(readFileSync(stepsFile, 'utf8')))
	const shown = sortPages(pages.filter(p => p.published || process.env.WORKFLOW_DRAFTS === '1'))
	const duplicate = featuredProblem(shown)
	if (duplicate) problems.push({ slug: 'workflow-library', message: duplicate, blocking: true })
	const shotsFile = resolve(import.meta.dirname, 'shots.json')
	const shots: Record<string, Shot> = existsSync(shotsFile) ? JSON.parse(readFileSync(shotsFile, 'utf8')) : {}
	const shotOf = (page: WorkflowPage) => {
		const template = JSON.parse(readFileSync(join(libraryRoot, page.slug, 'template.json'), 'utf8'))
		const problem = shotProblem(shots[page.slug], template, resolve(import.meta.dirname, '../public/workflows', page.slug))
		if (!problem) return shots[page.slug]!
		problems.push({ slug: page.slug, message: problem, blocking: page.published })
		return null
	}
	return {
		problems,
		pages: shown.map(p => ({ ...p, related: relatedPages(p, shown), shot: shotOf(p) })),
	}
}

/** Puts the pages in #workflow-library, and each shown template's template.json and example files under /workflows/<slug>/. */
export default defineNuxtModule<{ pages?: WorkflowPage[] }>({
	meta: { name: 'workflow-library' },
	setup(options, nuxt) {
		const cache = join(nuxt.options.rootDir, 'node_modules/.cache/workflow-library')
		const out = join(cache, 'public')
		rmSync(cache, { recursive: true, force: true })
		mkdirSync(out, { recursive: true })
		writeFileSync(join(cache, 'pages.json'), JSON.stringify(options.pages ?? []))
		nuxt.options.alias['#workflow-library'] = join(cache, 'pages.json')

		for (const page of options.pages ?? []) {
			mkdirSync(join(out, page.slug), { recursive: true })
			cpSync(join(libraryRoot, page.slug, 'template.json'), join(out, page.slug, 'template.json'))
			const example = join(libraryRoot, page.slug, 'example')
			for (const file of Object.keys(page.example?.assets ?? {})) {
				if (existsSync(join(example, file))) cpSync(join(example, file), join(out, page.slug, file))
			}
		}
		nuxt.options.nitro.publicAssets ??= []
		nuxt.options.nitro.publicAssets.push({ dir: out, baseURL: '/workflows', maxAge: 3600, fallthrough: true })
	},
})
