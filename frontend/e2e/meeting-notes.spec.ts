import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { expect, test } from './base'
import { openSection, signIn } from './helpers'

const headers = { 'X-Avenvail-Request': '1', 'Origin': new URL(process.env.AVENVAIL_E2E_URL ?? 'http://localhost:8080').origin }
/** How the Avenvail server reaches this test's fake services: host.docker.internal when it runs in Docker. */
const fakesHost = process.env.AVENVAIL_E2E_FAKES_HOST ?? 'localhost'

const segments = [
	{ start: 0, end: 4.5, text: 'Welcome to the launch planning call.' },
	{ start: 5, end: 9, text: 'We agreed to ship the beta on Friday.' },
	{ start: 9.5, end: 13, text: 'Priya will write the release notes.' },
]
const notes = '## Summary\nThe team planned the beta launch.\n\n## Decisions\n- Ship the beta on Friday.\n\n## Follow-ups\n- Priya: write the release notes.'

/** A speech-to-text server and an AI provider with OpenAI's API, answering like a real meeting was recorded. */
async function fakeServices() {
	const requests: { path: string, body: string }[] = []
	const server: Server = createServer((req, res) => {
		const chunks: Buffer[] = []
		req.on('data', c => chunks.push(c))
		req.on('end', () => {
			const body = Buffer.concat(chunks).toString('latin1')
			requests.push({ path: req.url ?? '', body })
			const json = (value: unknown) => {
				res.writeHead(200, { 'Content-Type': 'application/json' })
				res.end(JSON.stringify(value))
			}
			if (req.url === '/v1/audio/transcriptions') {
				return json({ task: 'transcribe', language: 'english', duration: 13.2, text: segments.map(s => s.text).join(' '), segments: segments.map((s, id) => ({ id, ...s })) })
			}
			if (req.url === '/v1/chat/completions') {
				const content = JSON.parse(body).response_format ? JSON.stringify({ category: 'planning', confidence: 0.9, reason: 'They plan a launch.' }) : notes
				return json({ model: 'llama3.2', choices: [{ index: 0, message: { role: 'assistant', content }, finish_reason: 'stop' }], usage: { prompt_tokens: 100, completion_tokens: 40 } })
			}
			if (req.url === '/v1/models') return json({ data: [{ id: 'llama3.2' }, { id: 'whisper-1' }] })
			res.writeHead(404).end()
		})
	})
	await new Promise<void>(resolve => server.listen(0, '0.0.0.0', resolve))
	const url = `http://${fakesHost}:${(server.address() as AddressInfo).port}/v1`
	return { url, requests, close: () => new Promise(resolve => server.close(resolve)) }
}

test('meeting notes template: an uploaded recording is transcribed, summarized and filed', async ({ page }) => {
	test.setTimeout(120_000)
	const fakes = await fakeServices()
	try {
		const run = Date.now().toString(36)
		await signIn(page)
		const post = async (path: string, data: unknown, status = 201) => {
			const response = await page.request.post(path, { headers, data })
			expect(response.status(), await response.text()).toBe(status)
			return response.status() === 204 ? null : await response.json() as { id: string }
		}
		const speech = await post('/api/v1/connections', { typeId: 'avenvail.transcription.openai-compatible', presetId: 'generic', name: `Speech ${run}`, settings: { baseUrl: fakes.url, model: 'whisper-1', timestamps: 'segments' } })
		const ai = await post('/api/v1/connections', { typeId: 'avenvail.ai.openai-compatible', presetId: 'custom', name: `AI ${run}`, settings: { baseUrl: fakes.url, defaultModel: 'llama3.2', anyModelStructuredOutput: true } })
		const folder = await post('/api/v1/folders', { name: `e2e-${run}-recordings` })
		const workflow = await post('/api/v1/workflows/import', {
			templateId: 'avenvail.transcription.meeting-notes',
			name: `e2e-${run}-meeting-notes`,
			resources: { transcription: { id: speech!.id }, ai: { id: ai!.id }, recordings: { id: folder!.id } },
		})
		await post(`/api/v1/workflows/${workflow!.id}/publish`, undefined, 200)
		await post(`/api/v1/workflows/${workflow!.id}/enable`, undefined, 200)

		const name = `e2e-${run}-launch-call.mp3`
		const mp3 = Buffer.from([0x49, 0x44, 0x33, 4, 0, 0, 0, 0, 0, 0, 0xFF, 0xFB, 0x90, 0x00])
		const upload = await page.request.post(`/api/v1/uploads?folderId=${folder!.id}`, { headers, multipart: { file: { name, mimeType: 'audio/mpeg', buffer: mp3 } } })
		expect(upload.status(), await upload.text()).toBe(201)
		const file = await upload.json() as { id: string }

		await expect.poll(async () => {
			const detail = await (await page.request.get(`/api/v1/files/${file.id}`)).json() as { attachments: { name: string }[] }
			return detail.attachments.map(a => a.name).sort()
		}, { timeout: 60_000 }).toEqual(['Meeting notes', 'Transcript', 'Transcript segments'])
		expect(fakes.requests.filter(r => r.path === '/v1/audio/transcriptions')).toHaveLength(1)
		expect(fakes.requests.find(r => r.path === '/v1/chat/completions')?.body).toContain('Priya will write the release notes.')

		await page.goto(`/?file=${file.id}`)
		const detail = page.getByTestId('file-detail')
		await expect(detail).toContainText('Meetings / Planning')
		await openSection(detail, 'attachments')
		await expect(detail).toContainText('Meeting notes')
		await detail.getByRole('tab', { name: 'Transcript' }).click()
		await expect(detail.getByTestId('transcript')).toContainText('We agreed to ship the beta on Friday.')
	}
	finally {
		await fakes.close()
	}
})
