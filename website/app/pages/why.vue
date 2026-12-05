<template>
	<main id="content" class="px-4 pt-12 pb-24 sm:px-6 sm:pt-16 lg:pt-20">
		<article class="mx-auto max-w-(--site-width)">
			<header class="grid gap-8 lg:grid-cols-12 lg:gap-10">
				<div class="lg:col-span-8">
					<SectionLabel index="00">
						Why Avenvail
					</SectionLabel>
					<h1 class="mt-6 text-[2.5rem] leading-[1.02] font-semibold tracking-[-0.04em] text-balance text-highlighted sm:text-6xl">
						It started as a PHP script for my screenshots.
					</h1>
				</div>
				<p class="text-lg leading-relaxed text-toned lg:col-span-4 lg:self-end">
					Brendan Ostrom, who builds and maintains Avenvail, on what it replaced, why nothing else fit, and how it's made.
				</p>
			</header>

			<div class="mt-16 grid gap-x-10 gap-y-14 lg:grid-cols-12">
				<section v-for="(part, i) in story" :key="part.title" :aria-labelledby="part.id" class="grid gap-4 border-t border-(--ui-border-accented) pt-6 lg:col-span-12 lg:grid-cols-12 lg:gap-10">
					<div class="lg:col-span-4">
						<p class="font-mono text-xs text-primary">
							{{ String(i + 1).padStart(2, '0') }}
						</p>
						<h2 :id="part.id" class="mt-2 text-2xl font-semibold tracking-tight text-balance text-highlighted">
							{{ part.title }}
						</h2>
					</div>
					<div class="space-y-5 text-lg leading-relaxed text-toned lg:col-span-7 lg:col-start-6">
						<template v-for="(paragraph, j) in part.body" :key="j">
							<p>{{ paragraph }}</p>
							<ul v-if="part.id === 'stack' && j === 1" class="divide-y divide-default border-y border-default text-base">
								<li v-for="row in stack" :key="row.job" class="grid gap-1 py-3 sm:grid-cols-[11rem_1fr] sm:gap-4">
									<span class="font-medium text-highlighted">{{ row.job }}</span>
									<span>{{ row.tools }}</span>
								</li>
							</ul>
						</template>
					</div>
				</section>
			</div>

			<footer class="mt-20 grid gap-6 border-t border-(--ui-border-accented) pt-8 lg:grid-cols-12 lg:gap-10">
				<p class="text-lg leading-relaxed text-toned lg:col-span-7">
					If one of the tools above already covers what you need, use it. The <a :href="links.comparisons" class="text-highlighted underline decoration-(--ui-border-accented) underline-offset-4 hover:decoration-current">comparisons</a> are honest about where they go further than Avenvail. If you want everything in one place, start here.
				</p>
				<div class="flex flex-wrap items-start gap-3 lg:col-span-4 lg:col-start-9 lg:justify-end">
					<UButton to="/#install" label="Install Avenvail" size="lg" class="font-semibold" />
					<UButton :href="links.github" label="View on GitHub" icon="i-simple-icons-github" color="neutral" variant="outline" size="lg" />
				</div>
			</footer>
		</article>
	</main>
</template>

<script setup lang="ts">
const { links } = useAppConfig()

const title = 'Why Avenvail: from a PHP uploader to a file library'
const description = 'Why Brendan Ostrom built Avenvail: the screenshot setup it replaced, the tools it would otherwise take to match it, and how it is built.'
const url = 'https://avenvail.dev/why'

useSeoMeta({ title, description, ogTitle: title, ogDescription: description, ogUrl: url, ogType: 'article' })
useHead({ link: [{ rel: 'canonical', href: url }] })

const stack = [
	{ job: 'ShareX hosting', tools: 'Zipline, XBackBone or chibisafe' },
	{ job: 'Workflows and AI', tools: 'n8n or Node-RED, for webhooks, schedules and model calls' },
	{ job: 'Text recognition', tools: 'Paperless-ngx, for OCR on documents' },
	{ job: 'Careful sharing', tools: 'Pingvin Share X or PicoShare, for passwords and upload requests' },
	{ job: 'Sign-in and alerts', tools: 'Pocket ID or Authentik, plus ntfy' },
]

const story = [
	{
		id: 'start',
		title: 'Where it started',
		body: [
			'Years ago I had a shared cPanel host and a janky PHP script that acted as a custom ShareX uploader. It worked: I pressed a key, a screenshot uploaded, a link landed on my clipboard.',
			'What it didn\'t do was help me find anything later. Screenshots piled up with random names, and I had no way to sort through them or search for the one I needed. So I added OCR, to make the text inside each image searchable.',
			'Shared hosting can\'t run background jobs, so every upload had to wait for OCR to finish before it returned. That was far too slow. I moved the same PHP file to a DigitalOcean Droplet with a janky worker setup to do the OCR on the side. It worked well enough.',
			'Then AI got good and cheap enough to be useful, and I wanted it to tag and sort my screenshots for me. I kept building on that messy foundation, one more script at a time.',
		],
	},
	{
		id: 'stack',
		title: 'Looking for something that already existed',
		body: [
			'A couple of years ago I built a homelab and went looking for a proper replacement. I found great projects, but none of them did what I needed. Immich is excellent for photos, but it isn\'t built for screenshots, documents and the processing I wanted. Zipline hosts uploads well, but it didn\'t solve finding and sorting them.',
			'Matching what I wanted with existing open source tools means running several of them side by side:',
			'Each of those is good at its job. The trouble is the glue between them. A workflow tool like n8n can call APIs, but it can\'t see inside your file library, so tagging a file, filling in a field or moving it to a folder means wiring services together by hand. You also end up with five logins, five backups and five interfaces. Avenvail does all of this in one app, with one sign-in, one backup and one place to look.',
		],
	},
	{
		id: 'grew',
		title: 'From my tool to a project',
		body: [
			'I first built Avenvail just for me. It already had workflows, but they were hardcoded JSON steps, nothing like the visual editor and test runs it has now.',
			'Then I showed it to a friend who had recently built their own homelab. They asked whether it could do this, and that, and that. Answering those questions turned it into what it is today: a visual workflow editor where you can test a draft against a real file, and a plugin system that every built-in step, integration and AI provider is written against.',
			'I only add features I would use myself. Then I widen each one into something I think the broader self-hosting community can use too. Avenvail is for people like me and my friend: self-hosters who keep a lot of files and want them findable, organized and handled automatically, on a server they own.',
		],
	},
	{
		id: 'proud',
		title: 'What I\'m proudest of',
		body: [
			'The architecture. I\'m a software engineer by profession and use nearly the same stack at work: ASP.NET Core with Vue (plain Vue there, Nuxt here). Avenvail is where I got to apply the practices I\'ve learned over my career from the start, and see them hold up.',
			'Every significant decision is written down as an architecture decision record in the repository. The code is tested, documented and, as far as I could make it, self-documenting. Features live in plugins with clear contracts, so adding a new step or integration doesn\'t mean touching the core.',
		],
	},
	{
		id: 'ai',
		title: 'How it\'s built',
		body: [
			'I want to be upfront about this: AI writes much of Avenvail\'s code. I use it as a tool, not as the one making the decisions.',
			'I planned the whole system myself to keep it clean and extensible. I designed the interface too. I\'m not a designer, but I didn\'t want the default component-library look. I review every change the AI writes and correct anything that looks off, and I test each feature by hand before it\'s merged.',
			'I take pride in this work, and using AI doesn\'t take away from that.',
		],
	},
]
</script>
