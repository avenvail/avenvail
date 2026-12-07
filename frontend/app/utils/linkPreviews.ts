import type * as Api from '~/api/generated'

/** The variables a link preview template can use; the server fills the same names (ShareEmbeds.Variables). */
export const linkPreviewVariables = ['file.name', 'file.size', 'file.type', 'file.uploaded', 'file.width', 'file.height', 'user.name'] as const

export type LinkPreviewVariable = typeof linkPreviewVariables[number]

export const defaultLinkPreviewSiteName = 'Avenvail'

export interface LinkPreviewForm {
	enabled: boolean
	title: string
	description: string
	siteName: string
	color: string
}

export function linkPreviewForm(settings?: Partial<Api.ShareEmbedSettings> | null): LinkPreviewForm {
	return {
		enabled: settings?.enabled ?? true,
		title: settings?.title ?? '',
		description: settings?.description ?? '',
		siteName: settings?.siteName ?? '',
		color: settings?.color ?? '',
	}
}

const colorPattern = /^#[0-9a-f]{6}$/i
const variablePattern = /\{([a-z]+\.[a-z]+)\}/g

export type LinkPreviewError = 'colorInvalid' | 'titleTooLong' | 'descriptionTooLong' | 'siteNameTooLong'

export function linkPreviewError(form: LinkPreviewForm): LinkPreviewError | null {
	if (form.title.trim().length > linkPreviewLimit('title')) return 'titleTooLong'
	if (form.description.trim().length > linkPreviewLimit('description')) return 'descriptionTooLong'
	if (form.siteName.trim().length > linkPreviewLimit('siteName')) return 'siteNameTooLong'
	if (form.color.trim() && !colorPattern.test(form.color.trim())) return 'colorInvalid'
	return null
}

export function linkPreviewBody(form: LinkPreviewForm): Api.ShareEmbedSettings {
	const blank = (v: string) => v.trim() || null
	return {
		enabled: form.enabled,
		title: blank(form.title),
		description: blank(form.description),
		siteName: blank(form.siteName),
		color: blank(form.color)?.toUpperCase() ?? null,
	}
}

/** Fills known variables like the server does; unknown ones stay as typed. */
export function renderLinkPreview(template: string, values: Partial<Record<LinkPreviewVariable, string>>) {
	return template.replace(variablePattern, (match, name: string) => values[name as LinkPreviewVariable] ?? match).trim()
}

/** What an app would show for a share of the sample file: empty templates fall back like they do on share pages. */
export function linkPreviewSample(form: LinkPreviewForm, values: Partial<Record<LinkPreviewVariable, string>>) {
	const pick = (template: string) => template.trim() ? renderLinkPreview(template, values) || null : null
	return {
		title: pick(form.title) ?? values['file.name'] ?? '',
		description: pick(form.description),
		siteName: pick(form.siteName) ?? defaultLinkPreviewSiteName,
		color: colorPattern.test(form.color.trim()) ? form.color.trim() : null,
	}
}

/** The server's ShareEmbeds limits. */
export function linkPreviewLimit(field: 'title' | 'description' | 'siteName') {
	return { title: 200, description: 500, siteName: 100 }[field]
}
