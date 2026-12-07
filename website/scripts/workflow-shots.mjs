#!/usr/bin/env node
// Takes each workflow template's canvas screenshot and social image from the public demo build.
// Build the demo first: `pnpm demo:generate` in frontend/. Usage: pnpm workflow-shots [slug ...]
import { spawn } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { chromium } from 'playwright'
import sharp from 'sharp'
import { workflowPages } from '../workflows/module.ts'

const root = resolve(import.meta.dirname, '..')
const port = 4181
const demo = `http://127.0.0.1:${port}`
const shotsFile = join(root, 'workflows', 'shots.json')
const padding = 40

process.env.WORKFLOW_DRAFTS = '1'
const escape = text => text.replace(/[<&]/g, c => c === '<' ? '&lt;' : '&amp;')
const pages = workflowPages().pages.filter(p => !process.argv[2] || process.argv.slice(2).includes(p.slug))
const shots = JSON.parse(readFileSync(shotsFile, 'utf8'))

const server = spawn(process.execPath, [join(root, '../frontend/demo/scripts/serve.mjs')], { env: { ...process.env, PORT: String(port) }, stdio: 'ignore' })
const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
try {
	await new Promise(r => setTimeout(r, 1000))
	for (const page of pages) {
		const context = await browser.newContext({ viewport: { width: 1440, height: 2400 }, deviceScaleFactor: 2, colorScheme: 'dark' })
		const tab = await context.newPage()
		await tab.goto(`${demo}/automations/templates/${page.slug}`, { waitUntil: 'networkidle' })
		const preview = tab.getByTestId('template-preview')
		await preview.evaluate((el) => {
			el.style.height = '1700px'
		})
		await tab.waitForTimeout(300)
		await preview.getByTestId('canvas-fit').click()
		await tab.waitForTimeout(800)

		const nodes = await preview.locator('.vue-flow__node').evaluateAll(els => els.map((el) => {
			const r = el.getBoundingClientRect()
			return { x: r.x, y: r.y, right: r.right, bottom: r.bottom }
		}))
		const box = {
			x: Math.min(...nodes.map(n => n.x)) - padding,
			y: Math.min(...nodes.map(n => n.y)) - padding,
		}
		box.width = Math.max(...nodes.map(n => n.right)) + padding - box.x
		box.height = Math.max(...nodes.map(n => n.bottom)) + padding - box.y
		const png = await tab.screenshot({ clip: box })
		await context.close()

		const out = join(root, 'public', 'workflows', page.slug)
		mkdirSync(out, { recursive: true })
		const size = { width: Math.round(box.width), height: Math.round(box.height) }
		await sharp(png).webp({ quality: 88 }).toFile(join(out, 'canvas@2x.webp'))
		await sharp(png).resize(size.width).webp({ quality: 88 }).toFile(join(out, 'canvas.webp'))
		shots[page.slug] = size

		const social = await browser.newPage({ viewport: { width: 1200, height: 630 } })
		const image = `data:image/png;base64,${png.toString('base64')}`
		await social.setContent(`<html><body style="margin:0;width:1200px;height:630px;background:#101014;color:#f4f4f5;font-family:Inter,'DejaVu Sans',sans-serif;display:flex;overflow:hidden">
			<div style="flex:1;padding:64px;display:flex;flex-direction:column;justify-content:space-between">
				<div>
					<div style="font-size:20px;color:#a394e9;letter-spacing:.06em">WORKFLOW TEMPLATE</div>
					<div style="margin-top:22px;font-size:54px;line-height:1.08;font-weight:600;letter-spacing:-.03em">${escape(page.title)}</div>
				</div>
				<div style="font-size:26px;color:#a1a1aa">avenvail.dev/workflows</div>
			</div>
			<div style="width:430px;height:630px;display:flex;justify-content:center;background:#18181b;border-left:1px solid #27272a;overflow:hidden">
				<img src="${image}" style="width:${size.width}px;height:auto;align-self:${size.height > 630 ? 'flex-start' : 'center'};margin-top:${size.height > 630 ? '24px' : '0'}">
			</div>
		</body></html>`)
		await social.screenshot({ path: join(out, 'og.png') })
		await social.close()
		console.log(`${page.slug}: canvas ${size.width}x${size.height}, og.png`)
	}
	writeFileSync(shotsFile, `${JSON.stringify(Object.fromEntries(Object.entries(shots).sort()), null, '\t')}\n`)
}
finally {
	await browser.close()
	server.kill()
}
