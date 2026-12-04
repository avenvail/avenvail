import { execFileSync } from 'node:child_process'
import { readdirSync } from 'node:fs'
import { join, relative } from 'node:path'

export interface SitemapUrl {
	loc: string
	lastmod?: string
}

export function routeOf(file: string): string {
	const segments = file.replace(/\.md$/, '').split('/').map(segment => segment.replace(/^\d+\./, ''))
	if (segments.at(-1) === 'index') segments.pop()
	return `/${segments.join('/')}`
}

function markdownFiles(dir: string): string[] {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name)
		if (entry.isDirectory()) return markdownFiles(path)
		return entry.name.endsWith('.md') ? [path] : []
	})
}

function git(args: string[], cwd: string) {
	try {
		return execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim()
	}
	catch {
		return ''
	}
}

export function sitemapUrls(contentDir: string, extraRoutes: string[] = []): SitemapUrl[] {
	const fullHistory = git(['rev-parse', '--is-shallow-repository'], contentDir) === 'false'
	const urls: SitemapUrl[] = markdownFiles(contentDir).map((file) => {
		const loc = routeOf(relative(contentDir, file).replaceAll('\\', '/'))
		const lastmod = fullHistory ? git(['log', '-1', '--format=%cI', '--', file], contentDir) : ''
		return lastmod ? { loc, lastmod } : { loc }
	})
	return [...urls, ...extraRoutes.map(loc => ({ loc }))].sort((a, b) => a.loc.localeCompare(b.loc))
}
