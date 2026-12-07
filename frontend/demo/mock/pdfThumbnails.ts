import { loadPdfjs, pdfAssets } from '~/utils/pdf'

const maxEdge = 800
const cache = new Map<string, Promise<Blob | null>>()

/** The server renders PDF thumbnails with PDFium; the demo draws the first page in the browser instead, once per upload. */
export function pdfThumbnail(id: string, pdf: Blob): Promise<Blob | null> {
	let thumbnail = cache.get(id)
	if (!thumbnail) {
		thumbnail = render(pdf).catch(() => null)
		cache.set(id, thumbnail)
	}
	return thumbnail
}

async function render(pdf: Blob) {
	const pdfjs = await loadPdfjs()
	const task = pdfjs.getDocument({ data: new Uint8Array(await pdf.arrayBuffer()), ...pdfAssets, enableXfa: false })
	try {
		const page = await (await task.promise).getPage(1)
		const base = page.getViewport({ scale: 1 })
		const viewport = page.getViewport({ scale: maxEdge / Math.max(base.width, base.height) })
		const canvas = document.createElement('canvas')
		canvas.width = Math.round(viewport.width)
		canvas.height = Math.round(viewport.height)
		await page.render({ canvas, viewport }).promise
		return await new Promise<Blob | null>(resolve => canvas.toBlob(resolve, 'image/webp', 0.8))
	}
	finally {
		void task.destroy()
	}
}
