import { execFile } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, symlinkSync, writeFileSync } from 'node:fs'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, beforeEach, describe, expect, it } from 'vitest'

const info = { baseUrl: 'https://files.example.test', uploadUrl: 'https://files.example.test/api/v1/uploads', shortLinkUrl: 'https://files.example.test/api/v1/short-links' } as InstanceInfo
const token = 'avn_test\'token'

interface Received { authorization?: string, body: string }
type Reply = (n: number, base: string) => { status: number, body: string }

const linkReply: Reply = (n, base) => ({ status: 201, body: JSON.stringify({ id: 'x', url: `${base}/s/${n}`, thumbnailUrl: 't' }, null, 2) })

let server: Server
let base = ''
let received: Received[] = []
let reply: Reply = linkReply

function which(name: string) {
	for (const dir of ['/usr/local/bin', '/usr/bin', '/bin']) {
		if (existsSync(join(dir, name))) return join(dir, name)
	}
	return null
}

function fakeBin(dir: string, name: string, body: string) {
	const path = join(dir, name)
	writeFileSync(path, `#!/usr/bin/env bash\n${body}\n`)
	chmodSync(path, 0o755)
}

interface RunOptions { args?: string[], parser?: 'jq' | 'python3' | 'none', macNotify?: boolean }

/** Runs a generated script with real curl against a local server; capture tools, clipboard and notifications are stubs. */
function run(script: string, { args = [], parser = 'jq', macNotify = false }: RunOptions = {}) {
	const dir = mkdtempSync(join(tmpdir(), 'avenvail-client-'))
	const bin = join(dir, 'bin')
	mkdirSync(bin)
	for (const tool of ['bash', 'curl', 'sed', 'mktemp', 'rm', 'date', 'basename', 'cat', ...(parser === 'none' ? [] : [parser])]) {
		symlinkSync(which(tool)!, join(bin, tool))
	}
	fakeBin(bin, 'flameshot', `: > "${dir}/captured"; printf png`)
	fakeBin(bin, 'spectacle', 'out=""; while [ $# -gt 0 ]; do [ "$1" = --output ] && out="$2"; shift; done; printf png > "$out"')
	fakeBin(bin, 'xclip', `cat > "${dir}/clipboard"`)
	fakeBin(bin, macNotify ? 'osascript' : 'notify-send', `printf '%s\\n' "$@" >> "${dir}/notify.log"`)
	writeFileSync(join(dir, 'script.sh'), script.replace(info.uploadUrl, `${base}/api/v1/uploads`))
	return new Promise<{ status: number, stdout: string, captured: boolean, clipboard: string, notify: string }>((resolve) => {
		execFile(join(bin, 'bash'), [join(dir, 'script.sh'), ...args], { env: { PATH: bin, HOME: dir }, encoding: 'utf8' }, (error, stdout) => {
			const read = (name: string) => existsSync(join(dir, name)) ? readFileSync(join(dir, name), 'utf8') : ''
			resolve({ status: error ? (error.code as number) : 0, stdout, captured: existsSync(join(dir, 'captured')), clipboard: read('clipboard'), notify: read('notify.log') })
		})
	})
}

describe('client configs', () => {
	it('builds an iShare uploader that reads the link from the response', () => {
		const config = clientConfig('ishare', info, token)!
		expect(config.fileName).toBe('avenvail-files.example.test.iscu')
		expect(JSON.parse(config.content)).toEqual({
			name: 'Avenvail (files.example.test)',
			requestURL: info.uploadUrl,
			headers: { Authorization: `Bearer ${token}` },
			fileFormName: 'file',
			requestBodyType: 'multipartFormData',
			responseURL: '{{url}}',
		})
	})

	it('builds a ShareX URL shortener that posts the link as JSON', () => {
		const config = shortenerConfig(info, token)
		expect(config.fileName).toBe('avenvail-files.example.test-short-links.sxcu')
		const parsed = JSON.parse(config.content)
		expect(parsed).toMatchObject({
			DestinationType: 'URLShortener',
			RequestMethod: 'POST',
			RequestURL: 'https://files.example.test/api/v1/short-links',
			Headers: { Authorization: `Bearer ${token}` },
			Body: 'JSON',
			URL: '{json:url}',
			ErrorMessage: '{json:detail}',
		})
		expect(JSON.parse(parsed.Data.replace('{input}', 'https://example.com/?a="b"'.replaceAll('"', '\\"')))).toEqual({ url: 'https://example.com/?a="b"' })
	})

	it('keeps the ShareX config as before', () => {
		const config = clientConfig('sharex', info, token)!
		expect(config.fileName).toBe('avenvail-files.example.test.sxcu')
		expect(JSON.parse(config.content)).toEqual(sxcu(info, token))
	})

	it('can copy the share page link instead of the file link', () => {
		expect(JSON.parse(clientConfig('sharex', info, token, 'page')!.content).URL).toBe('{json:shareUrl}')
		expect(JSON.parse(clientConfig('ishare', info, token, 'page')!.content).responseURL).toBe('{{shareUrl}}')
		const script = clientConfig('script', info, token, 'page')!.content
		expect(script).toContain('jq -er \'.shareUrl | select')
		expect(script).not.toContain('.url |')
	})

	it('has no file for curl', () => {
		expect(clientConfig('curl', info, token)).toBeNull()
	})
})

describe.skipIf(process.platform === 'win32' || !which('curl'))('generated scripts', () => {
	beforeAll(async () => {
		server = createServer((req, res) => {
			const chunks: Buffer[] = []
			req.on('data', chunk => chunks.push(chunk))
			req.on('end', () => {
				received.push({ authorization: req.headers.authorization, body: Buffer.concat(chunks).toString('utf8') })
				const { status, body } = reply(received.length, base)
				res.writeHead(status, { 'Content-Type': 'application/json' }).end(body)
			})
		})
		await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve))
		base = `http://127.0.0.1:${(server.address() as AddressInfo).port}`
	})
	afterAll(() => new Promise<void>(resolve => server.close(() => resolve())))
	beforeEach(() => {
		received = []
		reply = linkReply
	})

	it.each(['flameshot', 'spectacle'] as const)('%s script captures, uploads with the token and copies the link', async (tool) => {
		const result = await run(uploadScript(info, token, tool))
		expect(result.status).toBe(0)
		expect(result.captured).toBe(tool === 'flameshot')
		expect(received).toHaveLength(1)
		expect(received[0]!.authorization).toBe(`Bearer ${token}`)
		expect(received[0]!.body).toMatch(/filename="screenshot-\d{8}-\d{6}\.png"[\s\S]*\r\n\r\npng\r\n/)
		expect(result.clipboard).toBe(`${base}/s/1`)
		expect(result.notify).toContain(`${base}/s/1`)
	})

	it.each(['jq', 'python3'] as const)('page link scripts copy the share page (%s)', async (parser) => {
		if (!which(parser)) return
		reply = (n, b) => ({ status: 201, body: JSON.stringify({ url: `${b}/s/${n}/raw`, shareUrl: `${b}/s/${n}` }) })
		const result = await run(uploadScript(info, token, 'flameshot', 'page'), { parser })
		expect(result.status).toBe(0)
		expect(result.clipboard).toBe(`${base}/s/1`)
	})

	it.each(['jq', 'python3'] as const)('upload script sends files with awkward names and copies every link (%s)', async (parser) => {
		if (!which(parser)) return
		const dir = mkdtempSync(join(tmpdir(), 'avenvail-files-'))
		const awkward = join(dir, 'a,b;type=evil "c" \\d.txt')
		const plain = join(dir, 'two words.txt')
		writeFileSync(awkward, 'first')
		writeFileSync(plain, 'second')
		const result = await run(uploadScript(info, token, 'script'), { args: [awkward, plain], parser })
		expect(result.status).toBe(0)
		expect(received.map(r => r.body.split('\r\n\r\n')[1]!.split('\r\n')[0])).toEqual(['first', 'second'])
		expect(received[0]!.body).toContain('filename="a,b;type=evil %22c%22 \\d.txt"')
		expect(received[0]!.body).not.toContain('Content-Type: evil')
		expect(result.stdout).toBe(`${base}/s/1\n${base}/s/2\n`)
		expect(result.clipboard).toBe(`${base}/s/1\n${base}/s/2`)
	})

	it('reports a refused upload and exits with an error', async () => {
		reply = () => ({ status: 500, body: '{"error":"boom"}' })
		const result = await run(uploadScript(info, token, 'flameshot'))
		expect(result.status).toBe(1)
		expect(result.clipboard).toBe('')
		expect(result.notify).toContain('Upload failed')
	})

	it.each([
		['jq', 'a page instead of JSON', '<html>ok</html>'],
		['jq', 'JSON without a link', '{"id":"x"}'],
		['jq', 'an empty link', '{"url":""}'],
		['python3', 'a page instead of JSON', '<html>ok</html>'],
		['python3', 'JSON without a link', '{"id":"x"}'],
		['python3', 'an empty link', '{"url":""}'],
	] as const)('%s: a successful response with %s is a failure', async (parser, _, body) => {
		if (!which(parser)) return
		reply = () => ({ status: 200, body })
		const result = await run(uploadScript(info, token, 'script'), { args: ['/etc/hostname'], parser })
		expect(result.status).toBe(1)
		expect(result.stdout).toBe('')
		expect(result.clipboard).toBe('')
		expect(result.notify).toContain('Upload failed')
	})

	it.each(['flameshot', 'script'] as const)('%s script stops before capturing or uploading when it cannot read the response', async (tool) => {
		const result = await run(uploadScript(info, token, tool), { args: ['/etc/hostname'], parser: 'none' })
		expect(result.status).toBe(1)
		expect(received).toHaveLength(0)
		expect(result.captured).toBe(false)
		expect(result.notify).toContain('Install curl, and jq or python3')
	})

	it('passes macOS notification text as arguments, not as AppleScript', async () => {
		const dir = mkdtempSync(join(tmpdir(), 'avenvail-files-'))
		const name = 'x" & (do shell script "touch pwned") & ".txt'
		writeFileSync(join(dir, name), 'data')
		reply = () => ({ status: 200, body: '{}' })
		const result = await run(uploadScript(info, token, 'script'), { args: [join(dir, name)], macNotify: true })
		expect(result.status).toBe(1)
		expect(result.notify.split('\n')).toEqual([
			'-e', 'on run argv',
			'-e', 'display notification (item 2 of argv) with title (item 1 of argv)',
			'-e', 'end run',
			'Upload failed', name, '',
		])
	})
})
