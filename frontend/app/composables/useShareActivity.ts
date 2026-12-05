import type * as Api from '~/api/generated'

type ShareCounts = Pick<Api.ShareItem, 'views' | 'downloads' | 'maxDownloads'>

/** "12 views" and "3 of 5 downloads" for a share link. */
export function useShareCounts() {
	const { t } = useI18n()
	return (s: ShareCounts) => ({
		views: t('sharing.views', { n: s.views }, s.views),
		downloads: s.maxDownloads != null
			? t('sharing.downloadsOf', { used: s.downloads, max: s.maxDownloads }, s.maxDownloads)
			: t('sharing.downloads', { n: s.downloads }, s.downloads),
	})
}

/** "12 views · 3 of 5 downloads", for a share link's row. */
export function useShareActivity() {
	const counts = useShareCounts()
	return (s: ShareCounts) => {
		const c = counts(s)
		return `${c.views} · ${c.downloads}`
	}
}
