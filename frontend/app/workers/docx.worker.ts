import { docxToHtml } from './docxConvert'
import type { WordConversion } from '../utils/docx'

self.onmessage = async (e: MessageEvent<ArrayBuffer>) => {
	let result: WordConversion
	try {
		result = { html: await docxToHtml(e.data) }
	}
	catch (error) {
		result = { error: String(error) }
	}
	self.postMessage(result)
}
