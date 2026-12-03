import type { CreatedToken, InstanceInfo, UploadResponse } from './useApi'

export const tokenScopes: { value: string, key: string }[] = [
	{ value: 'upload:create', key: 'uploadCreate' },
	{ value: 'shares:create', key: 'sharesCreate' },
	{ value: 'files:read', key: 'filesRead' },
	{ value: 'files:write', key: 'filesWrite' },
]

export const shareXScopes = ['upload:create', 'shares:create']

export function sxcu(info: InstanceInfo, token: string) {
	return {
		Version: '18.0.1',
		Name: `Avenvail (${new URL(info.baseUrl).host})`,
		DestinationType: 'ImageUploader, TextUploader, FileUploader',
		RequestMethod: 'POST',
		RequestURL: info.uploadUrl,
		Headers: { Authorization: `Bearer ${token}` },
		Body: 'MultipartFormData',
		FileFormName: 'file',
		URL: '{json:url}',
		ThumbnailURL: '{json:thumbnailUrl}',
		DeletionURL: '{json:deletionUrl}',
		ErrorMessage: '{json:detail}',
	}
}

export function downloadSxcu(info: InstanceInfo, created: CreatedToken) {
	const blob = new Blob([JSON.stringify(sxcu(info, created.token), null, 2)], { type: 'application/json' })
	const url = URL.createObjectURL(blob)
	const a = document.createElement('a')
	a.href = url
	a.download = `avenvail-${new URL(info.baseUrl).hostname}.sxcu`
	a.click()
	setTimeout(() => URL.revokeObjectURL(url), 1000)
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
