import type { CopiedLink } from './clients'
import type { InstanceInfo, UploadResponse } from './useApi'

export const tokenScopes: { value: string, key: string }[] = [
	{ value: 'upload:create', key: 'uploadCreate' },
	{ value: 'shares:create', key: 'sharesCreate' },
	{ value: 'files:read', key: 'filesRead' },
	{ value: 'files:write', key: 'filesWrite' },
]

export const shareXScopes = ['upload:create', 'shares:create']

export function sxcu(info: InstanceInfo, token: string, link: CopiedLink = 'file') {
	return {
		Version: '18.0.1',
		Name: `Avenvail (${new URL(info.baseUrl).host})`,
		DestinationType: 'ImageUploader, TextUploader, FileUploader',
		RequestMethod: 'POST',
		RequestURL: info.uploadUrl,
		Headers: { Authorization: `Bearer ${token}` },
		Body: 'MultipartFormData',
		FileFormName: 'file',
		URL: `{json:${responseLinkField(link)}}`,
		ThumbnailURL: '{json:thumbnailUrl}',
		DeletionURL: '{json:deletionUrl}',
		ErrorMessage: '{json:detail}',
	}
}

/** A second ShareX config for Destinations › URL shortener; the upload config can't shorten. */
export function sxcuShortener(info: InstanceInfo, token: string) {
	return {
		Version: '18.0.1',
		Name: `Avenvail short links (${new URL(info.baseUrl).host})`,
		DestinationType: 'URLShortener',
		RequestMethod: 'POST',
		RequestURL: info.shortLinkUrl,
		Headers: { Authorization: `Bearer ${token}` },
		Body: 'JSON',
		Data: '{"url":"{input}"}',
		URL: '{json:url}',
		ErrorMessage: '{json:detail}',
	}
}

export function curlExample(info: InstanceInfo, token: string) {
	return `curl -H "Authorization: Bearer ${token}" -F "file=@screenshot.png" ${info.uploadUrl}`
}

export const linkExpiryDays = [1, 7, 30, 90, 365]

function testImage(label: string): Promise<Blob> {
	const canvas = document.createElement('canvas')
	canvas.width = 480
	canvas.height = 240
	const ctx = canvas.getContext('2d')!
	ctx.fillStyle = '#7c3aed'
	ctx.fillRect(0, 0, canvas.width, canvas.height)
	ctx.fillStyle = '#ffffff'
	ctx.font = '600 28px system-ui, sans-serif'
	ctx.textAlign = 'center'
	ctx.textBaseline = 'middle'
	ctx.fillText(label, canvas.width / 2, canvas.height / 2 - 18)
	ctx.font = '16px system-ui, sans-serif'
	ctx.fillText(new Date().toISOString(), canvas.width / 2, canvas.height / 2 + 22)
	return new Promise((resolve, reject) => canvas.toBlob(b => b ? resolve(b) : reject(new Error('canvas')), 'image/png'))
}

/** Uploads like ShareX does: bearer token only, no session cookie. */
export async function testUpload(token: string, label: string): Promise<UploadResponse> {
	const body = new FormData()
	body.append('file', await testImage(label), 'avenvail-test.png')
	// eslint-disable-next-line no-restricted-syntax -- a ShareX client sends no session or CSRF header
	return await $fetch<UploadResponse>('/api/v1/uploads', {
		method: 'POST',
		body,
		credentials: 'omit',
		headers: { Authorization: `Bearer ${token}` },
	})
}
