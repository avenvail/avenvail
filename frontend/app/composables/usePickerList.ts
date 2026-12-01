export interface PickerRow<T = PickerEntry> {
  key: string
  entry: T
}

export function usePickerList<T extends object = PickerEntry>(rows: Ref<PickerRow<T>[]>, onChoose: (entry: T) => void) {
  const listId = useId()
  const active = ref(0)
  let chosen = false

  const rowId = (key: string) => `${listId}-${key.replace(/[^\w-]/g, '_')}`
  const activeRow = computed(() => rows.value[active.value])
  const activeId = computed(() => activeRow.value ? rowId(activeRow.value.key) : undefined)

  watch(rows, () => { active.value = 0 })
  watch(activeId, id => nextTick(() => {
    if (id) document.getElementById(id)?.scrollIntoView({ block: 'nearest' })
  }))

  function move(by: number) {
    const count = rows.value.length
    if (!count) return
    active.value = Math.min(count - 1, Math.max(0, active.value + by))
  }

  function choose(entry: T | undefined) {
    if (!entry || (entry as { unavailable?: unknown }).unavailable || chosen) return
    chosen = true
    onChoose(entry)
  }

  function reset() {
    chosen = false
    active.value = 0
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.isComposing) return
    const step = { ArrowDown: 1, ArrowUp: -1, PageDown: 5, PageUp: -5 }[e.key]
    if (step) {
      e.preventDefault()
      move(step)
    }
    else if (e.key === 'Enter') {
      e.preventDefault()
      choose(activeRow.value?.entry)
    }
  }

  return { listId, active, activeId, rowId, choose, reset, onKeydown, wasChosen: () => chosen }
}
