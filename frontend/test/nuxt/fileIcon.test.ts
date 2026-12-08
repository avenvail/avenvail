import { describe, expect, it } from 'vitest'

const docx = 'application/vnd.openxmlformats-officedocument.wordprocessingml.document'
const xlsx = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'
const pptx = 'application/vnd.openxmlformats-officedocument.presentationml.presentation'

describe('fileIcon', () => {
	it('gives documents an icon for their kind', () => {
		expect(fileIcon(docx)).toBe('i-lucide-file-type')
		expect(fileIcon('application/msword')).toBe('i-lucide-file-type')
		expect(fileIcon('application/vnd.oasis.opendocument.text')).toBe('i-lucide-file-type')
		expect(fileIcon('text/rtf')).toBe('i-lucide-file-type')
		expect(fileIcon(xlsx)).toBe('i-lucide-file-spreadsheet')
		expect(fileIcon('text/csv')).toBe('i-lucide-file-spreadsheet')
		expect(fileIcon(pptx)).toBe('i-lucide-presentation')
		expect(fileIcon('application/epub+zip')).toBe('i-lucide-book-open-text')
		expect(fileIcon('message/rfc822')).toBe('i-lucide-mail')
		expect(fileIcon('application/zip')).toBe('i-lucide-file-archive')
	})

	it('keeps the icons other files had', () => {
		expect(fileIcon('application/pdf')).toBe('i-lucide-file-text')
		expect(fileIcon('text/plain; charset=utf-16le')).toBe('i-lucide-file-text')
		expect(fileIcon('image/png')).toBe('i-lucide-file-image')
		expect(fileIcon('application/octet-stream')).toBe('i-lucide-file')
	})
})

describe('previewKind', () => {
	it('previews documents the server reads text from', () => {
		for (const type of [docx, xlsx, pptx, 'application/vnd.oasis.opendocument.spreadsheet', 'application/rtf', 'text/rtf', 'application/epub+zip', 'message/rfc822']) {
			expect(previewKind(type)).toBe('document')
		}
	})

	it('leaves old binary Office files and text files as they were', () => {
		expect(previewKind('application/msword')).toBe('none')
		expect(previewKind('text/csv')).toBe('text')
		expect(previewKind('application/pdf')).toBe('pdf')
	})

	it('plays only video and audio browsers are sent to play', () => {
		expect(previewKind('video/mp4')).toBe('video')
		expect(previewKind('audio/aac')).toBe('audio')
		expect(previewKind('video/x-msvideo')).toBe('none')
		expect(previewKind('audio/x-ape')).toBe('none')
		expect(fileIcon('video/x-msvideo')).toBe('i-lucide-file-video')
	})

	it('knows Word documents, which open formatted', () => {
		expect(isWordDocument(docx)).toBe(true)
		expect(isWordDocument('application/vnd.oasis.opendocument.text')).toBe(false)
	})
})

describe('documentTextUrl', () => {
	it('reads it from a list item, or finds the attachment on a full file', () => {
		expect(documentTextUrl({ textUrl: '/t' })).toBe('/t')
		expect(documentTextUrl({ textUrl: null, attachments: [{ name: 'Document text', contentUrl: '/a' }] })).toBeNull()
		expect(documentTextUrl({ attachments: [{ name: 'Summary', contentUrl: '/s' }, { name: 'document TEXT', contentUrl: '/a' }] })).toBe('/a')
		expect(documentTextUrl({ attachments: [] })).toBeNull()
		expect(documentTextUrl({})).toBeNull()
	})
})
