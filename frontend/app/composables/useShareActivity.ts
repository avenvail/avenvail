import type * as Api from '~/api/generated'

/** "12 views · 3 of 5 downloads", for a share link's row. */
export function useShareActivity() {
	const { t } = useI18n()
	return (s: Pick<Api.ShareItem, 'views' | 'downloads' | 'maxDownloads'>) => {
		const views = t('sharing.views', { n: s.views }, s.views)
		const downloads = s.maxDownloads != null
			? t('sharing.downloadsOf', { n: s.downloads, max: s.maxDownloads }, s.maxDownloads)
			: t('sharing.downloads', { n: s.downloads }, s.downloads)
		return `${views} · ${downloads}`
	}
}
