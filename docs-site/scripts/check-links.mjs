import { access, readFile, readdir } from 'node:fs/promises'
import { join, relative } from 'node:path'

const root = new URL('../.output/public/', import.meta.url).pathname
const redirects = (await readFile(join(root, '_redirects'), 'utf8').catch(() => ''))
  .split('\n').filter(Boolean).map(line => line.split(' ')[0])

async function htmlFiles(dir) {
  const entries = await readdir(dir, { withFileTypes: true })
  const files = await Promise.all(entries.map(e => e.isDirectory() ? htmlFiles(join(dir, e.name)) : e.name.endsWith('.html') ? [join(dir, e.name)] : []))
  return files.flat()
}

function pathOf(file) {
  const path = `/${relative(root, file)}`.replace(/index\.html$/, '').replace(/\.html$/, '')
  return path.length > 1 ? path.replace(/\/$/, '') : '/'
}

const pages = new Map()
for (const file of await htmlFiles(root)) {
  const html = await readFile(file, 'utf8')
  if (/<meta http-equiv="refresh"/i.test(html)) continue
  const ids = new Set([...html.matchAll(/\sid="([^"]+)"/g)].map(m => m[1]))
  const main = html.match(/<main[\s\S]*<\/main>/)?.[0] ?? ''
  const links = [...main.matchAll(/<a[^>]*\shref="([^"]+)"/g)].map(m => m[1].replace(/&amp;/g, '&'))
  pages.set(pathOf(file), { ids, links })
}

const problems = []
for (const [path, { links }] of pages) {
  for (const href of links) {
    if (/^(https?:|mailto:)/.test(href)) continue
    const [target, hash] = href.split('#')
    const to = target ? target.replace(/\/$/, '') || '/' : path
    if (redirects.includes(to)) {
      problems.push(`${path}: links to redirected ${href}`)
      continue
    }
    const page = pages.get(to)
    if (!page && !hash && /\.[a-z0-9]+$/i.test(to) && await access(join(root, to)).then(() => true, () => false)) continue
    if (!page) problems.push(`${path}: missing page ${href}`)
    else if (hash && !page.ids.has(decodeURIComponent(hash))) problems.push(`${path}: missing anchor ${href}`)
  }
}

if (problems.length) {
  console.error(problems.join('\n'))
  process.exit(1)
}
console.log(`Checked links on ${pages.size} pages.`)
