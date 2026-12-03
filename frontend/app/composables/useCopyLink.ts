export function useCopyLink() {
	const { t } = useI18n()
	const toast = useToast()
	return async (url: string) => {
		try {
			await navigator.clipboard.writeText(url)
			toast.add({ title: t('fileDetail.linkCopied'), color: 'success', icon: 'i-lucide-link' })
		}
		catch {
			toast.add({ title: t('fileDetail.copyError'), description: url, color: 'warning', icon: 'i-lucide-clipboard-x' })
		}
	}
}
