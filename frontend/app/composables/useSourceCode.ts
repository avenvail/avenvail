import * as Api from '~/api/generated'

export function useSourceCode() {
	return useAsyncData('source-code', () => Api.getSourceCode().then(r => r.data), { server: false })
}
