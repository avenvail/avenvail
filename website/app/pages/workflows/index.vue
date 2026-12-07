<template>
	<main id="content" class="px-4 pt-12 pb-24 sm:px-6 sm:pt-16 lg:pt-20">
		<div class="mx-auto max-w-(--site-wide)">
			<header class="grid gap-8 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-8">
					<SectionLabel index="00">
						Workflow library
					</SectionLabel>
					<h1 class="mt-6 text-[2.5rem] leading-[1.02] font-semibold tracking-[-0.04em] text-balance text-highlighted sm:text-6xl">
						Workflow templates
					</h1>
				</div>
				<p class="text-lg leading-relaxed text-toned lg:col-span-4 lg:self-end">
					Ready-made workflows for Avenvail. Each one shows what it does, what it needs and a real run, and imports as a draft you can change.
				</p>
			</header>

			<section v-if="featured.length && !filtered" class="mt-12 border-t border-(--ui-border-accented) pt-8" aria-labelledby="featured">
				<h2 id="featured" class="text-2xl font-semibold tracking-tight text-highlighted">
					Featured
				</h2>
				<ul class="mt-4 grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
					<li v-for="page in featured" :key="page.slug" class="flex">
						<WorkflowsCard :page="page" class="w-full" />
					</li>
				</ul>
				<h2 class="mt-12 text-2xl font-semibold tracking-tight text-highlighted">
					All templates
				</h2>
			</section>

			<search class="grid gap-3 sm:grid-cols-2 lg:grid-cols-[minmax(0,2fr)_repeat(4,minmax(0,1fr))]" :class="featured.length && !filtered ? 'mt-4' : 'mt-12 border-t border-(--ui-border-accented) pt-6'">
				<UInput v-model="query" icon="i-lucide-search" placeholder="Search templates" aria-label="Search templates" size="lg" class="sm:col-span-2 lg:col-span-1" />
				<USelect v-model="category" :items="categoryItems" aria-label="Category" size="lg" />
				<USelect v-model="integration" :items="integrationItems" aria-label="Integration" size="lg" />
				<USelect v-model="trigger" :items="triggerItems" aria-label="Trigger" size="lg" />
				<USelect v-model="ai" :items="aiItems" aria-label="AI" size="lg" />
			</search>

			<p class="mt-6 text-sm text-muted" aria-live="polite">
				{{ shown.length === pages.length ? `${pages.length} templates` : `${shown.length} of ${pages.length} templates` }}
				<button v-if="filtered" type="button" class="ms-2 font-medium text-primary hover:underline" @click="clear">
					Clear filters
				</button>
			</p>

			<ul v-if="shown.length" class="mt-4 grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
				<li v-for="page in shown" :key="page.slug" class="flex">
					<WorkflowsCard :page="page" class="w-full" />
				</li>
			</ul>
			<p v-if="shown.length" class="mt-6 text-toned">
				Missing one you'd use? <a :href="requestUrl" class="font-medium text-primary hover:underline">Request a workflow</a> on GitHub.
			</p>
			<div v-else class="mt-4 rounded-xl border border-dashed border-(--ui-border-accented) px-6 py-12 text-center">
				<p class="text-lg font-medium text-highlighted">
					No template matches.
				</p>
				<p class="mt-2 text-toned">
					Try fewer filters, or <a :href="requestUrl" class="font-medium text-primary hover:underline">ask for a template</a> on GitHub.
				</p>
			</div>

			<aside class="mt-20 grid gap-6 border-t border-(--ui-border-accented) pt-8 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-7">
					<h2 class="text-2xl font-semibold tracking-tight text-highlighted">
						New to Avenvail?
					</h2>
					<p class="mt-3 text-lg leading-relaxed text-toned">
						Avenvail is a self-hosted file library with workflows. The built-in ones also come with every install: open <strong class="font-semibold text-highlighted">Workflows</strong>, then <strong class="font-semibold text-highlighted">New workflow › Browse templates</strong>.
					</p>
				</div>
				<div class="flex flex-wrap items-start gap-3 lg:col-span-4 lg:col-start-9 lg:justify-end">
					<UButton to="/#install" label="Install Avenvail" size="lg" class="font-semibold" />
					<UButton :href="links.demo" label="Explore the interactive demo" color="neutral" variant="outline" size="lg" />
				</div>
			</aside>
		</div>
	</main>
</template>

<script setup lang="ts">
import pages from '#workflow-library'
import { aiLabels, categories, integrationLabel } from '../../../workflows/labels'
import { featuredPages } from '../../../workflows/library'

const { links } = useAppConfig()
const requestUrl = `${links.github}/issues/new?template=workflow_request.yml`
const route = useRoute()
const router = useRouter()

const title = 'Workflow templates for Avenvail'
const description = 'Ready-made Avenvail workflows for screenshots, receipts, documents, photos and notifications, each with a real example run, the connections it needs and how to set it up.'
const url = 'https://avenvail.dev/workflows'
useSeoMeta({ title, description, ogTitle: title, ogDescription: description, ogUrl: url })
useHead({
	link: [{ rel: 'canonical', href: url }],
	script: [{
		type: 'application/ld+json',
		innerHTML: JSON.stringify({
			'@context': 'https://schema.org',
			'@type': 'BreadcrumbList',
			'itemListElement': [
				{ '@type': 'ListItem', 'position': 1, 'name': 'Avenvail', 'item': 'https://avenvail.dev/' },
				{ '@type': 'ListItem', 'position': 2, 'name': 'Workflow templates', 'item': url },
			],
		}),
	}],
})

const featured = featuredPages(pages)
const any = 'any'
const param = (name: string) => computed({
	get: () => typeof route.query[name] === 'string' && route.query[name] ? route.query[name] as string : (name === 'q' ? '' : any),
	set: (value: string) => router.replace({ query: { ...route.query, [name]: value && value !== any ? value : undefined } }),
})
const query = param('q')
const category = param('category')
const integration = param('integration')
const trigger = param('trigger')
const ai = param('ai')

function unique<T>(values: T[]) {
	return [...new Set(values)]
}
const categoryItems = [{ label: 'All categories', value: any }, ...Object.entries(categories).filter(([id]) => pages.some(p => p.category === id)).map(([value, label]) => ({ label, value }))]
const integrationItems = [{ label: 'All integrations', value: any }, ...unique(pages.flatMap(p => p.integrations)).filter(i => i !== 'ai').sort().map(value => ({ label: integrationLabel(value), value }))]
const triggerItems = [{ label: 'All triggers', value: any }, ...unique(pages.map(p => p.trigger.type)).map(value => ({ label: pages.find(p => p.trigger.type === value)!.trigger.name, value }))]
const aiItems = [{ label: 'With or without AI', value: any }, ...(['none', 'optional', 'required'] as const).filter(a => pages.some(p => p.ai === a)).map(value => ({ label: aiLabels[value], value }))]

const filtered = computed(() => !!query.value || [category, integration, trigger, ai].some(f => f.value !== any))
function clear() {
	router.replace({ query: {} })
}

const words = (text: string) => text.toLowerCase().normalize('NFKD').replace(/[̀-ͯ]/g, '').split(/[^a-z0-9]+/).filter(Boolean)
const shown = computed(() => {
	const wanted = words(query.value)
	return pages.filter((p) => {
		if (category.value !== any && p.category !== category.value) return false
		if (integration.value !== any && !p.integrations.includes(integration.value)) return false
		if (trigger.value !== any && p.trigger.type !== trigger.value) return false
		if (ai.value !== any && p.ai !== ai.value) return false
		if (!wanted.length) return true
		const haystack = words([p.title, p.name, p.summary, ...p.keywords, ...p.overview, ...p.integrations.map(integrationLabel)].join(' '))
		return wanted.every(w => haystack.some(h => h.startsWith(w)))
	})
})
</script>
