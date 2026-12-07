import * as Api from '~/api/generated'

/** The installed workflow templates in the UI language, shared by the gallery and the setup page. */
export function useWorkflowTemplates() {
	const { locale } = useI18n()
	const connections = useConnections()
	const { value: templates, loaded, refresh, ensure } = useSharedCache(
		'workflow-templates',
		async () => (await Api.listWorkflowTemplates({ query: { locale: locale.value } })).data.items,
		(): TemplateItem[] => [],
	)

	watch(locale, () => {
		if (loaded.value) refresh().catch(() => {})
	})

	function hasConnection(resource: TemplateResource) {
		return !resource.capability || connections.fitting(resource.capability, resource.capabilityVersion ?? 1, resource.features ?? []).length > 0
	}

	function statusOf(item: TemplateItem) {
		return templateStatus(item, hasConnection)
	}

	async function load(slug: string) {
		return (await Api.getWorkflowTemplate({ path: { slug }, query: { locale: locale.value } })).data
	}

	async function inspect(document: unknown) {
		return (await Api.inspectWorkflowTemplate({ body: { template: document }, query: { locale: locale.value } })).data
	}

	return { templates, loaded, refresh, ensure, hasConnection, statusOf, load, inspect }
}

/** A template file chosen with Import, kept while its setup page is open. */
export function useImportedTemplate() {
	return useState<{ item: TemplateItem, document: unknown } | null>('imported-template', () => null)
}

/** Reads a template file the person picked, checks it with the server and opens its setup page. */
export function useTemplateImport() {
	const { t } = useI18n()
	const toast = useToast()
	const { inspect } = useWorkflowTemplates()
	const imported = useImportedTemplate()

	async function importFile(event: Event) {
		const input = event.target as HTMLInputElement
		const file = input.files?.[0]
		input.value = ''
		if (!file) return
		try {
			let document: unknown
			try {
				document = JSON.parse(await file.text())
			}
			catch {
				throw new Error(t('automations.templates.notJson'))
			}
			imported.value = { item: await inspect(document), document }
			await navigateTo('/automations/templates/import')
		}
		catch (e) {
			toast.add({ title: t('automations.templates.importError'), description: e instanceof Error && !(e as { data?: unknown }).data ? e.message : problemMessage(e), color: 'error', icon: 'i-lucide-circle-alert' })
		}
	}

	return { importFile }
}
