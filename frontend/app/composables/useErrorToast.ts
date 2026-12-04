/** Shows an error toast: a translated title, and the API's problem message when there is an error. */
export function useErrorToast() {
	const toast = useToast()
	return (title: string, error?: unknown) => {
		toast.add({ title, description: error === undefined ? undefined : problemMessage(error), color: 'error', icon: 'i-lucide-circle-alert' })
	}
}
