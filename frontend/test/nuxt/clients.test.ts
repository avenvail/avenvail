import { execFileSync } from 'node:child_process'
import { chmodSync, existsSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { describe, expect, it } from 'vitest'

const info = { baseUrl: 'https://files.example.test', uploadUrl: 'https://files.example.test/api/v1/uploads' } as InstanceInfo
const token = 'avn_test\'token'

function fakeBin(dir: string, name: string, body: string) {
	const path = join(dir, name)
	writeFileSync(path, `#!/usr/bin/env bash\n${body}\n`)
	chmodSync(path, 0o755)
}

/** Runs a generated script with curl, the capture tools and the clipboard replaced by stubs. */
function run(script: string, args: string[] = [], curlExit = 0) {
	const dir = mkdtempSync(join(tmpdir(), 'avenvail-client-'))
	const bin = join(dir, 'bin')
	execFileSync('mkdir', [bin])
	fakeBin(bin, 'curl', `echo "$@" >> "${dir}/curl.log"; [ ${curlExit} -eq 0 ] || exit 22; n=$(wc -l < "${dir}/curl.log"); echo "{\\"id\\":\\"x\\",\\"url\\":\\"https://files.example.test/s/$n\\",\\"thumbnailUrl\\":\\"https://t\\",\\"deletionUrl\\":\\"https://d\\"}"`)
	fakeBin(bin, 'flameshot', 'printf png')
	fakeBin(bin, 'spectacle', 'out=""; while [ $# -gt 0 ]; do [ "$1" = --output ] && out="$2"; shift; done; printf png > "$out"')
	fakeBin(bin, 'xclip', `cat > "${dir}/clipboard"`)
	fakeBin(bin, 'notify-send', `echo "$@" >> "${dir}/notify.log"`)
	writeFileSync(join(dir, 'script.sh'), script)
	let status = 0
	let stdout = ''
	try {
		stdout = execFileSync('bash', [join(dir, 'script.sh'), ...args], { env: { PATH: `${bin}:/usr/bin:/bin`, HOME: dir }, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
	}
	catch (e) {
		status = (e as { status: number }).status
	}
	const read = (name: string) => existsSync(join(dir, name)) ? readFileSync(join(dir, name), 'utf8') : ''
	return { status, stdout, curl: read('curl.log'), clipboard: read('clipboard'), notify: read('notify.log') }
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

	it('keeps the ShareX config as before', () => {
		const config = clientConfig('sharex', info, token)!
		expect(config.fileName).toBe('avenvail-files.example.test.sxcu')
		expect(JSON.parse(config.content)).toEqual(sxcu(info, token))
	})

	it('has no file for curl', () => {
		expect(clientConfig('curl', info, token)).toBeNull()
	})
})

describe.skipIf(process.platform === 'win32')('generated scripts', () => {
	it.each(['flameshot', 'spectacle'] as const)('%s script captures, uploads with the token and copies the link', (tool) => {
		const result = run(uploadScript(info, token, tool))
		expect(result.status).toBe(0)
		expect(result.curl).toContain(`Authorization: Bearer ${token}`)
		expect(result.curl).toMatch(/file=@\/.+\/screenshot-\d{8}-\d{6}\.png/)
		expect(result.curl).toContain(info.uploadUrl)
		expect(result.clipboard).toBe('https://files.example.test/s/1')
		expect(result.notify).toContain('https://files.example.test/s/1')
	})

	it('upload script sends each file and copies every link', () => {
		const result = run(uploadScript(info, token, 'script'), ['/etc/hostname', '/etc/hosts'])
		expect(result.status).toBe(0)
		expect(result.stdout).toBe('https://files.example.test/s/1\nhttps://files.example.test/s/2\n')
		expect(result.clipboard).toBe('https://files.example.test/s/1\nhttps://files.example.test/s/2')
	})

	it('reports a failed upload and exits with an error', () => {
		const result = run(uploadScript(info, token, 'flameshot'), [], 1)
		expect(result.status).toBe(1)
		expect(result.clipboard).toBe('')
		expect(result.notify).toContain('Upload failed')
	})
})
