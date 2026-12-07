type Env = Record<string, string | undefined>

export function umamiScript(env: Env, domains: string[]) {
	const src = env.UMAMI_SCRIPT_URL?.trim()
	const websiteId = env.UMAMI_WEBSITE_ID?.trim()
	if (!src || !websiteId) return []
	if (!URL.canParse(src) || new URL(src).protocol !== 'https:') throw new Error('UMAMI_SCRIPT_URL must be an https URL')
	return [{
		'src': src,
		'defer': true,
		'data-website-id': websiteId,
		'data-domains': domains.join(','),
		'data-do-not-track': 'true',
	}]
}
