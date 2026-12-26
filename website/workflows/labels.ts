/** What each connection a template needs is called on the website, its icon and its docs page. */
export const integrations: Record<string, { label: string, icon: string, docs: string }> = {
	'ai': { label: 'AI', icon: 'i-lucide-sparkles', docs: '/connections/ai-providers' },
	'ocr': { label: 'OCR', icon: 'i-lucide-scan-text', docs: '/ocr' },
	'transcription': { label: 'Transcription', icon: 'i-lucide-audio-lines', docs: '/transcription/connections' },
	'notify': { label: 'Notifications', icon: 'i-lucide-bell', docs: '/connections/notifications' },
	'email': { label: 'Email', icon: 'i-lucide-mail', docs: '/connections/email' },
	'inbox': { label: 'Email inbox', icon: 'i-lucide-mail-open', docs: '/connections/email-inbox' },
	'avenvail.webdav.files': { label: 'WebDAV and Nextcloud', icon: 'i-lucide-hard-drive', docs: '/connections/storage' },
	'avenvail.s3.objects': { label: 'S3 storage', icon: 'i-lucide-cloud', docs: '/connections/storage' },
	'avenvail.paperless.documents': { label: 'Paperless-ngx', icon: 'i-simple-icons-paperlessngx', docs: '/connections/photos-and-documents' },
	'avenvail.immich.photos': { label: 'Immich', icon: 'i-simple-icons-immich', docs: '/connections/photos-and-documents' },
	'avenvail.homeassistant.api': { label: 'Home Assistant', icon: 'i-simple-icons-homeassistant', docs: '/connections/home-assistant' },
	'http': { label: 'HTTP', icon: 'i-lucide-globe', docs: '/connections' },
}

const media = { label: 'Avenvail Media worker', description: 'Reads and encodes videos on your server.', icon: 'i-lucide-clapperboard', docs: '/media/setup' }

/** Workers a template needs although it names no connection, by the step that reads what they found. */
export const workers: Record<string, { label: string, description: string, icon: string, docs: string, integration?: string }> = {
	'avenvail.transcription.transcribe@1': { label: 'Transcription', integration: 'transcription', description: 'Avenvail Transcription on your server, or a speech-to-text service, set up as a connection.', icon: 'i-lucide-audio-lines', docs: '/transcription' },
	'avenvail.media.read-metadata@1': media,
	...Object.fromEntries(['compress-video', 'convert-video', 'extract-audio', 'extract-video-frame', 'make-gif', 'trim-video', 'resize-video', 'change-frame-rate', 'modify-audio', 'remove-metadata'].map(id => [`avenvail.media.${id}@1`, media])),
}

export const categories: Record<string, string> = {
	'file-organization': 'File organization',
	'document-processing': 'Document processing',
	'image-processing': 'Image processing',
	'video-and-audio': 'Video & audio',
	'notifications': 'Notifications',
	'search': 'Search & indexing',
	'maintenance': 'Maintenance',
}

export const triggerIcons: Record<string, string> = {
	'avenvail.core.file-uploaded@1': 'i-lucide-upload',
	'avenvail.core.file-received@1': 'i-lucide-inbox',
	'avenvail.core.paste-saved@1': 'i-lucide-clipboard',
	'avenvail.core.tag-added@1': 'i-lucide-tag',
	'avenvail.core.field-changed@1': 'i-lucide-text-cursor-input',
	'avenvail.core.schedule@1': 'i-lucide-clock',
	'avenvail.core.webhook@1': 'i-lucide-webhook',
	'avenvail.core.email-received@1': 'i-lucide-mail-open',
	'avenvail.core.manual@1': 'i-lucide-play',
	'avenvail.core.file-processed@1': 'i-lucide-list-checks',
}

export const aiLabels = {
	none: 'No AI',
	optional: 'AI optional',
	required: 'AI required',
} as const

export function integrationLabel(id: string) {
	return integrations[id]?.label ?? id
}
