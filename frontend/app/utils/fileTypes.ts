export const fileTypePresets = ['image', 'video', 'audio', 'document', 'text', 'archive'] as const
export type FileTypePreset = typeof fileTypePresets[number]

const mimePattern = /^[a-z0-9][a-z0-9!#$&^_.+-]{0,126}\/(?:\*|[a-z0-9][a-z0-9!#$&^_.+-]{0,126})$/i

export const fileTypeIcons: Record<FileTypePreset, string> = {
	image: 'i-lucide-image',
	video: 'i-lucide-film',
	audio: 'i-lucide-music',
	document: 'i-lucide-file-text',
	text: 'i-lucide-file-code',
	archive: 'i-lucide-file-archive',
}

export function isFileTypePreset(value: string): value is FileTypePreset {
	return (fileTypePresets as readonly string[]).includes(value)
}

/** A kind of file or a MIME type as the server stores it, or null when the text is neither. */
export function parseFileType(text: string): string | null {
	const value = text.trim()
	const lower = value.toLowerCase()
	if (isFileTypePreset(lower)) return lower
	return mimePattern.test(value) ? lower : null
}

export function fileTypeLabel(t: (key: string) => string, value: string): string {
	return isFileTypePreset(value) ? t(`files.type.${value}`) : value
}
