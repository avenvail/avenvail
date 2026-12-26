import type * as Api from '~/api/generated'
import { typeOf } from './search'

interface SampleEmail { from: string, fromName: string, to: string, subject: string, text: string, daysAgo: number, attachments: { name: string, mimeType: string, size: number }[] }

/** Made-up emails, newest first. The demo never reads a mailbox. The first is what a test runs on when none is chosen. */
const emails: SampleEmail[] = [
	{
		from: 'orders@garden.example', fromName: 'Example Garden Supply', to: 'maya@example.com', subject: 'Your receipt', daysAgo: 1,
		text: 'Hi Maya,\n\nThank you for your order. Your receipt is attached.\n\nTotal: $42.00\n\nExample Garden Supply',
		attachments: [{ name: 'receipt.pdf', mimeType: 'application/pdf', size: 48_213 }],
	},
	{
		from: 'news@garden.example', fromName: 'Example Garden Supply', to: 'maya@example.com', subject: 'Spring bulbs are here', daysAgo: 2,
		text: 'Plan next year\'s garden with 20% off all bulbs this week.', attachments: [],
	},
	{
		from: 'billing@power.example', fromName: 'Example Power', to: 'maya@example.com', subject: 'Your November statement', daysAgo: 5,
		text: 'Your statement is attached. Amount due: $86.40 by December 15.',
		attachments: [{ name: 'statement-november.pdf', mimeType: 'application/pdf', size: 91_540 }],
	},
	{
		from: 'sam@example.com', fromName: 'Sam', to: 'maya@example.com', subject: 'Photos from Sunday', daysAgo: 8,
		text: 'Here are the two I promised!',
		attachments: [{ name: 'IMG_2231.jpg', mimeType: 'image/jpeg', size: 2_481_152 }, { name: 'IMG_2234.jpg', mimeType: 'image/jpeg', size: 2_190_336 }],
	},
	{
		from: 'desk@dentist.example', fromName: 'Example Dental', to: 'maya@example.com', subject: 'Dental check-up confirmed', daysAgo: 9,
		text: 'Hi Maya,\n\nYour appointment is confirmed for {upcoming} at 14:30.\n\nPlace: 12 Mill Lane\nNotes: Bring your insurance card.', attachments: [],
	},
]

export function mimeMatches(types: string[], mimeType: string) {
	return !types.length || types.some((t) => {
		if (!t.includes('/')) return typeOf(mimeType) === t
		return t.endsWith('/*') ? mimeType.startsWith(t.slice(0, -1)) : mimeType.split(';')[0] === t
	})
}

const receivedAt = (email: SampleEmail, now: string) => new Date(Date.parse(now) - email.daysAgo * 86_400_000).toISOString()
const fileName = (email: SampleEmail) => `${email.subject}.eml`
const sizeOf = (email: SampleEmail) => 2600 + email.attachments.reduce((sum, a) => sum + Math.round(a.size * 1.37), 0)

/** What the Email received trigger gives for a previewed email, or for the sample. Null when there's no such email. */
export function emailValues(now: string, id = 'email-0') {
	const email = emails.find((_, i) => id === `email-${i}`)
	if (!email) return null
	return {
		from: email.from, fromName: email.fromName, to: [email.to], cc: [], subject: email.subject,
		receivedAt: receivedAt(email, now), messageId: `${id}@${email.from.split('@')[1]}`, text: email.text.replace('{upcoming}', new Date(Date.parse(now) + 9 * 86_400_000).toISOString().slice(0, 10)), textTruncated: false,
		attachmentCount: email.attachments.length, attachments: email.attachments,
		message: { type: 'content', name: fileName(email), mimeType: 'message/rfc822', size: sizeOf(email) },
	}
}

/** Sample files that came from an email, as if a workflow had saved its attachments. */
const sourceEmails: Record<string, { from: string, fromName: string, subject: string }> = {
	'Dishwasher manual.pdf': { from: 'support@appliances.example', fromName: 'Example Appliances', subject: 'Your new dishwasher: manual and warranty' },
}

/** The email a file was saved from, which steps read as the file's `email`. */
export function sourceEmail(name: string, savedAt: string) {
	const email = sourceEmails[name]
	return email ? { ...email, date: new Date(Date.parse(savedAt) - 60_000).toISOString(), messageId: `manual@${email.from.split('@')[1]}` } : undefined
}

/** The attachments of the email a step works on. */
export function attachmentsOf(content: unknown) {
	return (emails.find(e => fileName(e) === (content as { name?: string } | null)?.name) ?? emails[0]!).attachments
}

export function previewEmails(settings: Record<string, unknown>, now: string): Api.PreviewedEmailItem[] {
	const list = (key: string) => (settings[key] as string[] | null | undefined) ?? []
	const address = (entries: string[], value: string) => entries.some(e => [value, value.split('@')[1]].includes(e.trim().toLowerCase()))
	const attachments = (settings.attachments as string | undefined) ?? 'any'
	return emails.map((email, i) => {
		const filters: [Api.PreviewedEmailItem['passed'][number], boolean, boolean][] = [
			['from', list('from').length > 0, address(list('from'), email.from)],
			['to', list('to').length > 0, address(list('to'), email.to)],
			['subject', list('subject').length > 0, list('subject').some(s => email.subject.toLowerCase().includes(s.trim().toLowerCase()))],
			['attachments', attachments !== 'any', attachments === 'without'
				? !email.attachments.length
				: email.attachments.some(a => attachments === 'with' || mimeMatches(list('attachmentTypes'), a.mimeType))],
		]
		const set = filters.filter(([, used]) => used)
		const missed = set.filter(([, , passes]) => !passes).map(([name]) => name)
		return {
			id: `email-${i}`, receivedAt: receivedAt(email, now), from: email.from, fromName: email.fromName, subject: email.subject, attachments: email.attachments.length,
			size: sizeOf(email), matches: !missed.length, passed: set.filter(([, , passes]) => passes).map(([name]) => name), missed, problem: null,
		}
	})
}

export const noChecks = { lastCheckedAt: null, nextCheckAt: null }

export function checkTimes(now: string) {
	const minutes = (n: number) => new Date(Date.parse(now) + n * 60_000).toISOString()
	return { lastCheckedAt: minutes(-1), nextCheckAt: minutes(4) }
}
