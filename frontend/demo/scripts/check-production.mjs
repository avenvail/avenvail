// Fails when a normal build (pnpm generate) contains any part of the public demo.
import { readdir, readFile } from 'node:fs/promises'
import { join, relative } from 'node:path'

const root = new URL('../../.output/public/', import.meta.url).pathname
const demoFiles = ['mockServiceWorker.js', 'demo-seed.json', 'demo-files']
const demoMarkers = ['setupWorker(', 'demo-seed.json', 'mockServiceWorker']
const problems = []

async function walk(dir) {
	for (const entry of await readdir(dir, { withFileTypes: true })) {
		const path = join(dir, entry.name)
		if (demoFiles.includes(entry.name)) problems.push(`${relative(root, path)} is a demo file`)
		else if (entry.isDirectory()) await walk(path)
		else if (/\.(?:js|mjs|html|json)$/.test(entry.name)) {
			const text = await readFile(path, 'utf8')
			const marker = demoMarkers.find(m => text.includes(m))
			if (marker) problems.push(`${relative(root, path)} contains ${marker}`)
		}
	}
}

await walk(root)
if (problems.length) {
	console.error(`The production build includes the demo:\n${problems.join('\n')}`)
	process.exit(1)
}
console.log('The production build leaves the demo out.')
