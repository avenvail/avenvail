import { defineCollection, defineContentConfig, z } from '@nuxt/content'

const card = z.object({
	title: z.string(),
	description: z.string(),
	icon: z.string().optional(),
	to: z.string(),
})

const section = z.object({ title: z.string(), items: z.array(card) })

export default defineContentConfig({
	collections: {
		landing: defineCollection({
			type: 'page',
			source: 'index.md',
			schema: z.object({
				start: section,
				explore: section,
				guides: section,
				community: z.object({
					title: z.string(),
					items: z.array(z.object({ label: z.string(), icon: z.string(), to: z.string() })),
				}),
			}),
		}),
		docs: defineCollection({
			type: 'page',
			source: { include: '**', exclude: ['index.md'] },
			schema: z.object({ section: z.string().optional() }),
		}),
	},
})
