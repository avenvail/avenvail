// Renders single frames for review: node scripts/stills.mjs 12.5 33 41.2 ... (seconds). Writes out/stills/<t>.png.
import { mkdirSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { bundle } from '@remotion/bundler'
import { renderStill, selectComposition } from '@remotion/renderer'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const out = join(root, 'out/stills')
mkdirSync(out, { recursive: true })
const serveUrl = await bundle({ entryPoint: join(root, 'src/index.ts'), publicDir: join(root, 'public') })
const browserExecutable = process.env.CHROMIUM_PATH || null
const composition = await selectComposition({ serveUrl, id: 'LaunchFilm', browserExecutable })
for (const arg of process.argv.slice(2)) {
	const frame = Math.round(Number(arg) * composition.fps)
	await renderStill({ serveUrl, composition, frame, output: join(out, `${arg}.png`), browserExecutable, scale: Number(process.env.SCALE ?? 0.5) })
	console.log('still', arg)
}
