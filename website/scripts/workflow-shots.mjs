#!/usr/bin/env node
// Takes each workflow template's canvas screenshots at 100%, horizontal from the editor and vertical from the gallery's
// preview, and its social image, from the public demo build.
// Build the demo first: `pnpm demo:generate` in frontend/. Usage: pnpm workflow-shots [slug ...]
import { spawn } from 'node:child_process'
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import { join, resolve } from 'node:path'
import { chromium } from 'playwright'
import sharp from 'sharp'
import { sameJson, templateHash } from '../workflows/library.ts'
import { workflowPages } from '../workflows/module.ts'

const root = resolve(import.meta.dirname, '..')
const port = 4181
const demo = `http://127.0.0.1:${port}`
const shotsFile = join(root, 'workflows', 'shots.json')
const padding = 40

async function nodesBox(scope) {
	const nodes = await scope.locator('.vue-flow__node').evaluateAll(els => els.map((el) => {
		const r = el.getBoundingClientRect()
		return { x: r.x, y: r.y, right: r.right, bottom: r.bottom }
	}))
	const x = Math.min(...nodes.map(n => n.x)) - padding
	const y = Math.min(...nodes.map(n => n.y)) - padding
	return { x, y, width: Math.max(...nodes.map(n => n.right)) + padding - x, height: Math.max(...nodes.map(n => n.bottom)) + padding - y }
}

process.env.WORKFLOW_DRAFTS = '1'
const escape = text => text.replace(/[<&]/g, c => c === '<' ? '&lt;' : '&amp;')
const pages = workflowPages().pages.filter(p => !process.argv[2] || process.argv.slice(2).includes(p.slug))
const shots = JSON.parse(readFileSync(shotsFile, 'utf8'))
const catalog = JSON.parse(readFileSync(join(root, '../workflow-library/catalog.json'), 'utf8'))

const server = spawn(process.execPath, [join(root, '../frontend/demo/scripts/serve.mjs')], { env: { ...process.env, PORT: String(port) }, stdio: 'ignore' })
const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
try {
	await new Promise(r => setTimeout(r, 1000))
	for (const page of pages) {
		const context = await browser.newContext({ viewport: { width: 1440, height: 2400 }, deviceScaleFactor: 2, colorScheme: 'dark' })
		const tab = await context.newPage()
		await tab.goto(`${demo}/automations/templates/${page.slug}`, { waitUntil: 'networkidle' })
		const template = JSON.parse(readFileSync(join(root, '../workflow-library', page.slug, 'template.json'), 'utf8'))
		const served = await tab.evaluate(async slug => (await fetch(`/api/v1/workflow-templates/${slug}`, { headers: { 'X-Avenvail-Request': '1' } })).json(), page.slug)
		const listing = item => ({ ...item, definition: null, layout: null })
		if (!sameJson(served.definition, template.definition) || !sameJson(listing(served), listing(catalog.find(c => c.slug === page.slug)))) {
			throw new Error(`The demo build has an older version of ${page.slug}. Run pnpm demo:generate in frontend/ again first.`)
		}
		const preview = tab.getByTestId('template-preview')
		await preview.evaluate((el) => {
			el.style.height = '1700px'
			el.classList.remove('bg-muted/40')
		})
		await tab.waitForTimeout(300)
		await preview.getByTestId('canvas-fit').click()
		await tab.waitForTimeout(800)
		const png = await tab.screenshot({ clip: await nodesBox(preview) })
		await preview.getByTestId('zoom-level').click()
		await tab.waitForTimeout(800)
		const tallBox = await nodesBox(preview)
		const tallFull = await tab.screenshot({ clip: tallBox })

		for (const select of await tab.locator('button[aria-haspopup="listbox"]').filter({ hasText: 'Choose a connection' }).all()) {
			await select.click()
			await tab.getByRole('option').first().click()
		}
		await tab.getByRole('button', { name: 'Create workflow' }).click()
		await tab.waitForURL(/\/automations\/(?!templates)[^/]+$/)
		const canvas = tab.getByTestId('workflow-canvas')
		await canvas.waitFor()
		await tab.setViewportSize({ width: 3600, height: 1000 })
		await tab.waitForTimeout(500)
		await canvas.getByTestId('canvas-fit').click()
		await tab.waitForTimeout(500)
		await canvas.getByTestId('zoom-level').click()
		await tab.waitForTimeout(800)
		const box = await nodesBox(canvas)
		const wide = await tab.screenshot({ clip: box })
		await context.close()

		const out = join(root, 'public', 'workflows', page.slug)
		mkdirSync(out, { recursive: true })
		const size = { width: Math.round(box.width), height: Math.round(box.height) }
		const vertical = { width: Math.round(tallBox.width), height: Math.round(tallBox.height) }
		await sharp(wide).webp({ quality: 88 }).toFile(join(out, 'canvas.webp'))
		await sharp(tallFull).webp({ quality: 88 }).toFile(join(out, 'canvas-vertical.webp'))
		shots[page.slug] = { ...size, vertical, template: templateHash(template) }
		const { width: tallWidth = 0, height: tallHeight = 0 } = await sharp(png).metadata()
		const tall = { width: Math.round(tallWidth / 2), height: Math.round(tallHeight / 2) }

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
				<img src="${image}" style="width:${tall.width}px;height:auto;align-self:${tall.height > 630 ? 'flex-start' : 'center'};margin-top:${tall.height > 630 ? '24px' : '0'}">
			</div>
		</body></html>`)
		await social.screenshot({ path: join(out, 'og.png') })
		await social.close()
		console.log(`${page.slug}: canvas ${size.width}x${size.height}, vertical ${vertical.width}x${vertical.height}, og.png`)
	}
	writeFileSync(shotsFile, `${JSON.stringify(Object.fromEntries(Object.entries(shots).sort()), null, '\t')}\n`)
}
finally {
	await browser.close()
	server.kill()
}
