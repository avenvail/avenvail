import workerUrl from 'pdfjs-dist/build/pdf.worker.min.mjs?url'

type Pdfjs = typeof import('pdfjs-dist')

let pdfjs: Promise<Pdfjs> | null = null

/** pdf.js, loaded the first time a PDF is opened. */
export function loadPdfjs(): Promise<Pdfjs> {
	pdfjs ??= import('pdfjs-dist').then((lib) => {
		lib.GlobalWorkerOptions.workerSrc = workerUrl
		return lib
	})
	return pdfjs
}

/** Served by the dashboard build (nuxt.config publicAssets), fetched only by PDFs that need them. */
export const pdfAssets = {
	cMapUrl: '/pdfjs/cmaps/',
	standardFontDataUrl: '/pdfjs/standard_fonts/',
	wasmUrl: '/pdfjs/wasm/',
	iccUrl: '/pdfjs/iccs/',
}

export const pdfZoomSteps = [0.25, 0.5, 0.75, 1, 1.25, 1.5, 2, 3, 4] as const

/** CSS pixels per PDF point at 100 %. */
export const cssUnitsPerPoint = 96 / 72

const maxAutoZoom = 1.25
const maxCanvasPixels = 16_777_216

/** Like pdf.js's own viewer: portrait pages fit the width up to 125 %, landscape pages fit whole. */
export function autoZoom(page: { width: number, height: number }, box: { width: number, height: number }, gap = 32) {
	if (page.width <= 0 || page.height <= 0) return 1
	const fitWidth = Math.max(box.width - gap, 1) / (page.width * cssUnitsPerPoint)
	const fitPage = Math.min(fitWidth, Math.max(box.height - gap, 1) / (page.height * cssUnitsPerPoint))
	return page.width > page.height ? Math.min(fitPage, maxAutoZoom) : Math.min(fitWidth, maxAutoZoom)
}

export function zoomIn(zoom: number) {
	return pdfZoomSteps.find(s => s > zoom + 0.001) ?? pdfZoomSteps[pdfZoomSteps.length - 1]!
}

export function zoomOut(zoom: number) {
	return [...pdfZoomSteps].reverse().find(s => s < zoom - 0.001) ?? pdfZoomSteps[0]
}

/** Device pixels per CSS pixel for a page canvas, lowered so huge pages stay within what browsers can allocate. */
export function canvasScale(cssWidth: number, cssHeight: number, devicePixelRatio: number) {
	const area = cssWidth * cssHeight * devicePixelRatio * devicePixelRatio
	return area > maxCanvasPixels ? Math.sqrt(maxCanvasPixels / (cssWidth * cssHeight)) : devicePixelRatio
}

/** The 1-based page that fills the middle of the visible area, from each page's top and bottom offset. */
export function currentPage(pages: { top: number, bottom: number }[], scrollTop: number, viewportHeight: number) {
	const middle = scrollTop + viewportHeight / 2
	const i = pages.findIndex(p => p.bottom >= middle)
	return i < 0 ? Math.max(pages.length, 1) : i + 1
}
