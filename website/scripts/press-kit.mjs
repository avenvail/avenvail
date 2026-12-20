#!/usr/bin/env node
// Builds press-kit/ (logos and PNG screenshots for directory listings and articles).
// Usage: pnpm press-kit   (run after pnpm screenshots so the screenshots are current)
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'
import sharp from 'sharp'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const repo = join(root, '..')
const outDir = join(repo, 'press-kit')
const logoDir = join(outDir, 'logo')
const shotsDir = join(outDir, 'screenshots')
const pathPattern = /<path[^>]*\/>/g

const favicon = readFileSync(join(repo, 'frontend', 'public', 'favicon.svg'), 'utf8')
const paths = favicon.match(pathPattern).join('')
const font = readFileSync(join(root, 'node_modules', '@fontsource-variable', 'inter', 'files', 'inter-latin-wght-normal.woff2')).toString('base64')

const themes = {
	'on-light': { mark: '#7560C5', text: '#18181b', background: '#ffffff' },
	'on-dark': { mark: '#A394E9', text: '#fafafa', background: '#101014' },
}
const screenshots = ['library', 'editor', 'run', 'search', 'inspector', 'shares', 'share-page', 'mobile-library']

const mark = (fill, viewBox = '2.5 0.5 66 66') => `<svg xmlns="http://www.w3.org/2000/svg" viewBox="${viewBox}" fill="${fill}">${paths}</svg>`

async function render(page, html, path) {
	await page.setContent(`<html><head><style>@font-face{font-family:Inter;src:url(data:font/woff2;base64,${font}) format('woff2');font-weight:100 900}body{margin:0;background:transparent}</style></head><body>${html}</body></html>`)
	await page.evaluate(() => document.fonts.ready)
	await page.locator('#subject').screenshot({ path, omitBackground: true })
}

rmSync(logoDir, { recursive: true, force: true })
rmSync(shotsDir, { recursive: true, force: true })
mkdirSync(logoDir, { recursive: true })
mkdirSync(shotsDir, { recursive: true })

writeFileSync(join(logoDir, 'avenvail-mark.svg'), favicon.replace('viewBox="0 0 64 64"', 'viewBox="2.5 0.5 66 66"'))

const browser = await chromium.launch(process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {})
const page = await browser.newPage({ viewport: { width: 1600, height: 1200 } })
for (const [name, theme] of Object.entries(themes)) {
	writeFileSync(join(logoDir, `avenvail-mark-${name}.svg`), `${mark(theme.mark)}\n`)
	for (const size of [512, 1024]) {
		await render(page, `<div id="subject" style="width:${size}px;height:${size}px">${mark(theme.mark)}</div>`, join(logoDir, `avenvail-mark-${name}-${size}.png`))
		await render(page, `<div id="subject" style="width:${size}px;height:${size}px;background:${theme.background}">${mark(theme.mark, '-14.5 -16.5 100 100')}</div>`, join(logoDir, `avenvail-icon-${name}-${size}.png`))
	}
	await render(page, `<div id="subject" style="display:inline-flex;align-items:center;gap:48px;padding:48px"><div style="width:195px;height:140px">${mark(theme.mark, '7 13 57 41')}</div><span style="font-family:Inter;font-weight:600;font-size:128px;letter-spacing:-0.025em;color:${theme.text}">avenvail</span></div>`, join(logoDir, `avenvail-logo-${name}.png`))
}
await browser.close()

for (const name of screenshots) {
	for (const theme of ['light', 'dark']) {
		await sharp(join(root, 'public', 'screenshots', `${name}-${theme}@2x.webp`)).png({ compressionLevel: 9 }).toFile(join(shotsDir, `${name}-${theme}.png`))
	}
}
