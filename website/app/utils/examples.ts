export interface ExampleStep {
	name: string
	detail: string
	icon: string
}

export interface Example {
	id: string
	label: string
	summary: string
	ai: false | string
	incoming: { name: string, detail: string, icon: string }
	steps: ExampleStep[]
	result: { label: string, value: string }[]
	docs: string
}

export const examples: Example[] = [
	{
		id: 'screenshots',
		label: 'Sort screenshots',
		summary: 'ShareX screenshots get a cleaner name and move into a folder for the month. Other PNGs stay put with a “to sort” tag.',
		ai: false,
		incoming: { name: 'Screenshot 2026-12-02 at 16.21.40.png', detail: 'Uploaded from ShareX', icon: 'i-lucide-image' },
		steps: [
			{ name: 'File uploaded', detail: 'PNG images', icon: 'i-lucide-upload' },
			{ name: 'Condition', detail: 'Name starts with “Screenshot”', icon: 'i-lucide-split' },
			{ name: 'Rename', detail: 'screenshot {{ upload date and time }}', icon: 'i-lucide-pencil' },
			{ name: 'Move to folder', detail: 'Screenshots, in a subfolder per month', icon: 'i-lucide-folder-input' },
		],
		result: [
			{ label: 'Name', value: 'screenshot 2026-12-02 162140.png' },
			{ label: 'Folder', value: 'Screenshots / 2026-12' },
			{ label: 'Any other PNG', value: 'Stays put, tagged “to sort”' },
		],
		docs: 'https://docs.avenvail.dev/automations/first-workflow',
	},
	{
		id: 'photos',
		label: 'Back up photos',
		summary: 'Saves a smaller copy of each new photo, with camera and location data removed, to a WebDAV server like Nextcloud or a NAS.',
		ai: false,
		incoming: { name: 'IMG_4021.jpg', detail: 'Uploaded to Photos, with camera and GPS metadata', icon: 'i-lucide-image' },
		steps: [
			{ name: 'File uploaded', detail: 'JPEG images in Photos', icon: 'i-lucide-upload' },
			{ name: 'Load content', detail: 'The uploaded file', icon: 'i-lucide-file-down' },
			{ name: 'Compress image', detail: 'Quality 82', icon: 'i-lucide-file-archive' },
			{ name: 'Remove image metadata', detail: 'Removes EXIF, including location', icon: 'i-lucide-eraser' },
			{ name: 'Copy to WebDAV', detail: 'Home NAS, Photos/2026', icon: 'i-lucide-hard-drive-upload' },
		],
		result: [
			{ label: 'In Avenvail', value: 'The original, unchanged' },
			{ label: 'On the NAS', value: 'Photos/2026/IMG_4021.jpg' },
			{ label: 'The copy', value: 'Smaller, with no camera or location data' },
		],
		docs: 'https://docs.avenvail.dev/guides/back-up-to-nextcloud',
	},
	{
		id: 'ocr',
		label: 'Search text in images',
		summary: 'Reads text from every new image locally on your server so it shows up in search.',
		ai: false,
		incoming: { name: 'label-smoked-plum-jam.png', detail: 'A photo of a jar label', icon: 'i-lucide-image' },
		steps: [
			{ name: 'File uploaded', detail: 'Images', icon: 'i-lucide-upload' },
			{ name: 'Load content', detail: 'The uploaded file', icon: 'i-lucide-file-down' },
			{ name: 'Extract text', detail: 'Avenvail OCR, automatic preset', icon: 'i-lucide-scan-text' },
			{ name: 'Add attachment', detail: '“OCR text”, kept with the file', icon: 'i-lucide-paperclip' },
		],
		result: [
			{ label: 'Attachment', value: 'OCR text: “Small batch · No. 14 Smoked Plum Jam…”' },
			{ label: 'Search', value: 'plum jam finds the image' },
		],
		docs: 'https://docs.avenvail.dev/guides/searchable-screenshots',
	},
	{
		id: 'receipts',
		label: 'Read receipts',
		summary: 'Spots receipts automatically, pulls out the merchant, date, and total into custom fields, and moves them to your Receipts folder.',
		ai: 'Needs an AI connection: a hosted provider, or a local model through Ollama or LM Studio.',
		incoming: { name: 'receipt-greenway-hardware.png', detail: 'A photo of a paper receipt', icon: 'i-lucide-receipt' },
		steps: [
			{ name: 'File uploaded', detail: 'Images', icon: 'i-lucide-upload' },
			{ name: 'Load content', detail: 'The uploaded file', icon: 'i-lucide-file-down' },
			{ name: 'AI detect', detail: 'Is this a receipt, invoice or order confirmation?', icon: 'i-lucide-scan-search' },
			{ name: 'AI extract', detail: 'Merchant, date and total', icon: 'i-lucide-scan-text' },
			{ name: 'Set field', detail: 'Three fields from the extracted values', icon: 'i-lucide-text-cursor-input' },
			{ name: 'Move to folder', detail: 'Receipts', icon: 'i-lucide-folder-input' },
		],
		result: [
			{ label: 'Merchant', value: 'Greenway Hardware' },
			{ label: 'Receipt date', value: 'Nov 22, 2026' },
			{ label: 'Total', value: '89.23' },
		],
		docs: 'https://docs.avenvail.dev/guides/extract-receipts',
	},
]
