import { describe, expect, it } from 'vitest'

const a4 = { width: 595, height: 842 }

describe('autoZoom', () => {
	it('fits a portrait page to the width, but no larger than 125 %', () => {
		expect(autoZoom(a4, { width: 400, height: 900 })).toBeCloseTo((400 - 32) / (595 * cssUnitsPerPoint))
		expect(autoZoom(a4, { width: 3000, height: 900 })).toBe(1.25)
	})

	it('fits a whole landscape page', () => {
		const slide = { width: 960, height: 540 }
		expect(autoZoom(slide, { width: 1600, height: 500 })).toBeCloseTo((500 - 32) / (540 * cssUnitsPerPoint))
	})

	it('falls back to 100 % for a page without a size', () => {
		expect(autoZoom({ width: 0, height: 0 }, { width: 800, height: 600 })).toBe(1)
	})
})

describe('zoom steps', () => {
	it('moves to the next step in either direction and stops at the ends', () => {
		expect(zoomIn(1)).toBe(1.25)
		expect(zoomIn(1.1)).toBe(1.25)
		expect(zoomOut(1.1)).toBe(1)
		expect(zoomIn(4)).toBe(4)
		expect(zoomOut(0.25)).toBe(0.25)
	})
})

describe('canvasScale', () => {
	it('uses the device pixel ratio for ordinary pages', () => {
		expect(canvasScale(800, 1100, 2)).toBe(2)
	})

	it('lowers the resolution of huge pages to stay under 16 megapixels', () => {
		const scale = canvasScale(4000, 6000, 2)
		expect(scale).toBeLessThan(2)
		expect(4000 * scale * 6000 * scale).toBeCloseTo(16_777_216, -2)
	})
})

describe('currentPage', () => {
	const pages = [{ top: 0, bottom: 1000 }, { top: 1016, bottom: 2016 }, { top: 2032, bottom: 3032 }]

	it('is the page under the middle of the view', () => {
		expect(currentPage(pages, 0, 600)).toBe(1)
		expect(currentPage(pages, 800, 600)).toBe(2)
		expect(currentPage(pages, 1900, 600)).toBe(3)
	})

	it('is the last page past the end and page 1 for an empty document', () => {
		expect(currentPage(pages, 5000, 600)).toBe(3)
		expect(currentPage([], 0, 600)).toBe(1)
	})
})

describe('previewKind', () => {
	it('opens PDFs in the PDF viewer', () => {
		expect(previewKind('application/pdf')).toBe('pdf')
	})
})
