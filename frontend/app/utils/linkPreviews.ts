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

type LinkPreviewField = 'title' | 'description' | 'siteName' | 'color'

const fieldErrors: Record<LinkPreviewField, LinkPreviewError> = { title: 'titleTooLong', description: 'descriptionTooLong', siteName: 'siteNameTooLong', color: 'colorInvalid' }

export function linkPreviewFieldError(form: LinkPreviewForm, field: LinkPreviewField): LinkPreviewError | null {
	const value = form[field].trim()
	const valid = field === 'color' ? !value || colorPattern.test(value) : value.length <= linkPreviewLimit(field)
	return valid ? null : fieldErrors[field]
}

const fields: LinkPreviewField[] = ['title', 'description', 'siteName', 'color']

/** Hidden fields don't block turning previews off; {@link linkPreviewSaveBody} keeps their saved values instead. */
export function linkPreviewError(form: LinkPreviewForm): LinkPreviewError | null {
	if (!form.enabled) return null
	for (const field of fields) {
		const error = linkPreviewFieldError(form, field)
		if (error) return error
	}
	return null
}

/** With previews off, an invalid hidden field is sent as last saved, so it neither blocks the save nor is stored. */
export function linkPreviewSaveBody(form: LinkPreviewForm, saved: LinkPreviewForm): Api.ShareEmbedSettings {
	if (form.enabled) return linkPreviewBody(form)
	const merged = { ...form }
	for (const field of fields) {
		if (linkPreviewFieldError(form, field)) merged[field] = saved[field]
	}
	return linkPreviewBody(merged)
}

/** Adds a variable to a template, or returns null when it would pass the field's limit. */
export function insertLinkPreviewVariable(current: string, variable: LinkPreviewVariable, field: 'title' | 'description' | 'siteName') {
	const next = `${current}${current && !current.endsWith(' ') ? ' ' : ''}{${variable}}`
	return next.trim().length <= linkPreviewLimit(field) ? next : null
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
