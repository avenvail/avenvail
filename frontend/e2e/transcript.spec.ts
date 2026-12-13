import AxeBuilder from '@axe-core/playwright'
import type { Page, Route } from '@playwright/test'
import { expect, test } from './base'
import { signIn } from './helpers'

/** A silent mono 8 kHz WAV, long enough to seek in. */
function silence(seconds: number) {
	const samples = 8000 * seconds
	const wav = Buffer.alloc(44 + samples * 2)
	wav.write('RIFF', 0)
	wav.writeUInt32LE(36 + samples * 2, 4)
	wav.write('WAVEfmt ', 8)
	wav.writeUInt32LE(16, 16)
	wav.writeUInt16LE(1, 20)
	wav.writeUInt16LE(1, 22)
	wav.writeUInt32LE(8000, 24)
	wav.writeUInt32LE(16000, 28)
	wav.writeUInt16LE(2, 32)
	wav.writeUInt16LE(16, 34)
	wav.write('data', 36)
	wav.writeUInt32LE(samples * 2, 40)
	return wav
}

const segments = [
	{ id: 0, start: 0, end: 2.5, text: 'Hello team.', speaker: null, confidence: null, words: null, edited: false },
	{ id: 1, start: 3, end: 5.5, text: 'The budget review is on Friday.', speaker: null, confidence: null, words: null, edited: false },
	{ id: 2, start: 6, end: 9, text: 'Bring the budget numbers.', speaker: null, confidence: null, words: null, edited: false },
]

function transcript(revision: number, list = segments) {
	return {
		revision, state: 'current', edited: revision > 1, engine: 'whisper.cpp', model: 'small', language: 'en', outputLanguage: 'en', duration: 10,
		hasTimings: true, translate: false, createdAt: new Date().toISOString(), updatedAt: new Date().toISOString(),
		document: {
			schema: 1, engine: 'whisper.cpp', model: 'small', connection: 'Avenvail Transcription', sourceBlobId: null, createdAt: new Date().toISOString(),
			language: 'en', languageProbability: 0.99, outputLanguage: 'en', duration: 10, confidence: null, text: list.map(s => s.text).join(' '), segments: list,
		},
	}
}

/** Serves a transcript for the file, since the e2e server has no transcription engine. */
async function withTranscript(page: Page, name: string) {
	let current = transcript(1)
	const edits: unknown[] = []
	await page.route(/\/api\/v1\/files\/[^/]+$/, async (route: Route) => {
		const response = await route.fetch()
		const file = await response.json()
		if (file.name === name) {
			file.attachments.push({
				id: '00000000-0000-0000-0000-000000000001', name: 'Transcript', kind: 'text', size: 80, contentUrl: `/api/v1/files/${file.id}/transcript.txt`, createdAt: file.createdAt,
				provenance: { source: 'transcript', tokenId: null, workflowId: null, workflowName: null, runId: null, stepId: null, at: file.createdAt },
			})
		}
		await route.fulfill({ response, json: file })
	})
	await page.route(/\/api\/v1\/files\/[^/]+\/transcript$/, route => route.fulfill({ json: current }))
	await page.route(/\/api\/v1\/files\/[^/]+\/transcript\.vtt/, route => route.fulfill({
		contentType: 'text/vtt',
		body: `WEBVTT\n\n${current.document.segments.map(s => `00:00:0${s.start.toFixed(3)} --> 00:00:0${s.end.toFixed(3)}\n${s.text}`).join('\n\n')}\n`,
	}))
	await page.route(/\/api\/v1\/files\/[^/]+\/transcript\/segments\/\d+$/, async (route) => {
		const body = route.request().postDataJSON() as { revision: number, text: string }
		edits.push(body)
		const id = Number(route.request().url().split('/').pop())
		current = transcript(current.revision + 1, current.document.segments.map(s => s.id === id ? { ...s, text: body.text, edited: true } : s))
		await route.fulfill({ json: current })
	})
	return { edits }
}

async function openRecording(page: Page) {
	const name = `e2e-${Date.now().toString(36)}-meeting.wav`
	await signIn(page)
	const { edits } = await withTranscript(page, name)
	await page.getByTestId('file-input').setInputFiles({ name, mimeType: 'audio/wav', buffer: silence(10) })
	await page.getByTestId('file-list').getByTestId('file-card').filter({ hasText: name }).click()
	const detail = page.getByTestId('file-detail')
	await expect(detail.getByTestId('transcript')).toBeVisible()
	return { detail, edits }
}

test('the transcript seeks the player, finds words and takes corrections', async ({ page }) => {
	const { detail, edits } = await openRecording(page)
	const list = detail.getByTestId('transcript-segments')
	await expect(list.getByRole('listitem')).toHaveCount(3)
	await expect(detail.getByTestId('transcript-details')).toContainText('English · small · Avenvail Transcription')
	await expect(detail.locator('audio track[kind="captions"]')).toHaveAttribute('srclang', 'en')

	await detail.getByRole('button', { name: 'Play from 0:03' }).click()
	await expect.poll(() => detail.locator('audio').evaluate((a: HTMLAudioElement) => a.currentTime)).toBe(3)
	await expect(list.locator('[aria-current="true"]')).toContainText('The budget review is on Friday.')

	await detail.getByRole('textbox', { name: 'Find in transcript' }).fill('budget')
	await expect(detail.getByTestId('transcript-matches')).toHaveText('1 of 2')
	await detail.getByRole('button', { name: 'Next match' }).click()
	await expect(detail.getByTestId('transcript-matches')).toHaveText('2 of 2')
	await expect(list.locator('mark')).toHaveCount(2)

	await list.getByRole('listitem').nth(1).hover()
	await detail.getByRole('button', { name: 'Correct the text at 0:03' }).click()
	await detail.getByTestId('transcript-segment-input').fill('The budget review moved to Monday.')
	await detail.getByTestId('transcript-segment-save').click()
	await expect(list.getByRole('listitem').nth(1)).toContainText('The budget review moved to Monday.')
	await expect(detail.getByTestId('transcript-edited')).toBeVisible()
	expect(edits).toEqual([{ revision: 1, text: 'The budget review moved to Monday.' }])
})

for (const scheme of ['light', 'dark'] as const) {
	test(`the transcript passes axe in ${scheme}`, async ({ page }, info) => {
		await page.emulateMedia({ colorScheme: scheme })
		const { detail } = await openRecording(page)
		await detail.getByRole('textbox', { name: 'Find in transcript' }).fill('budget')
		await expect(detail.getByTestId('transcript-matches')).toHaveText('1 of 2')
		await page.waitForLoadState('networkidle')
		const { violations } = await new AxeBuilder({ page })
			.include('[data-testid="transcript"]')
			.withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'])
			.analyze()
		const summary = violations.map(v => `${v.id} (${v.impact}): ${v.nodes.map(n => n.target.join(' ')).join(', ')}`)
		if (summary.length > 0) await info.attach('transcript', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' })
		expect(summary).toEqual([])
	})
}

test('the transcript fits a phone screen and seeks by tap', async ({ browser }) => {
	const context = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true })
	const page = await context.newPage()
	const { detail } = await openRecording(page)
	await detail.getByRole('button', { name: 'Play from 0:06' }).tap()
	await expect.poll(() => detail.locator('audio').evaluate((a: HTMLAudioElement) => a.currentTime)).toBe(6)
	expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0)
	await context.close()
})
