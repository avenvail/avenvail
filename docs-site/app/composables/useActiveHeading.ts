import type { TocLink } from '@nuxt/content'

function flatten(links: TocLink[]): string[] {
  return links.flatMap(link => [link.id, ...(link.children ? flatten(link.children) : [])])
}

export function useActiveHeading(links: MaybeRefOrGetter<TocLink[] | undefined>) {
  const active = ref<string>()
  const ids = computed(() => flatten(toValue(links) ?? []))
  let frame = 0

  function update() {
    frame = 0
    const offset = Number.parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--ui-header-height')) * 16 + 96
    const atBottom = window.innerHeight + window.scrollY >= document.documentElement.scrollHeight - 4
    let current: string | undefined
    for (const id of ids.value) {
      const el = document.getElementById(id)
      if (!el) continue
      if (el.getBoundingClientRect().top <= offset) current = id
      else break
    }
    if (atBottom && ids.value.length) {
      const last = ids.value[ids.value.length - 1]
      const lastEl = last ? document.getElementById(last) : null
      if (lastEl && lastEl.getBoundingClientRect().top < window.innerHeight) current = last
    }
    active.value = current ?? ids.value[0]
  }

  function schedule() {
    if (!frame) frame = requestAnimationFrame(update)
  }

  onMounted(() => {
    window.addEventListener('scroll', schedule, { passive: true })
    window.addEventListener('resize', schedule, { passive: true })
    nextTick(update)
  })
  onBeforeUnmount(() => {
    window.removeEventListener('scroll', schedule)
    window.removeEventListener('resize', schedule)
    if (frame) cancelAnimationFrame(frame)
  })
  watch(ids, () => nextTick(update))

  return active
}
