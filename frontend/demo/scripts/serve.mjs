// Serves the built demo like the Cloudflare Worker does: static files, and the app for every other path.
import { createReadStream } from 'node:fs'
import { stat } from 'node:fs/promises'
import { createServer } from 'node:http'
import { extname, join, normalize } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../../.output/public/', import.meta.url))
const port = Number(process.env.PORT ?? 4180)
const types = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.mjs': 'text/javascript', '.wasm': 'application/wasm', '.css': 'text/css', '.json': 'application/json', '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon', '.webmanifest': 'application/manifest+json', '.woff2': 'font/woff2' }

async function find(path) {
	const file = normalize(join(root, path))
	if (!file.startsWith(root)) return null
	try {
		const info = await stat(file)
		if (info.isFile()) return file
		if (info.isDirectory()) return find(join(path, 'index.html'))
	}
	catch {}
	return null
}

createServer(async (req, res) => {
	const path = decodeURIComponent(new URL(req.url, 'http://localhost').pathname)
	const file = (await find(path)) ?? join(root, '200.html')
	res.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream' })
	createReadStream(file).pipe(res)
}).listen(port, '127.0.0.1', () => console.log(`Demo on http://127.0.0.1:${port}`))
