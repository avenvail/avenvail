export function useLastValue<T>(source: Ref<T | null | undefined>) {
	const last = shallowRef<T | null>(source.value ?? null)
	watch(source, (value) => {
		if (value != null) last.value = value
	})
	return last
}
