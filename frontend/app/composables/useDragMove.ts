const fileType = 'application/x-avenvail-file'
const folderType = 'application/x-avenvail-folder'

export interface DraggedFile {
  id: string
  name: string
  revision: number
  folderId: string | null
}

export function useDragMove() {
  const { t } = useI18n()
  const toast = useToast()
  const { byId, subtree, refresh } = useFolders()
  const draggedFolder = useState<string | null>('drag-folder', () => null)
  const movedFile = useState<FileDetail | null>('drag-moved-file', () => null)
  const movedMany = useState('drag-moved-many', () => 0)
  const failed = useState('drag-move-failed', () => 0)

  function startFile(e: DragEvent, files: DraggedFile[]) {
    if (!e.dataTransfer || !files.length) return
    e.dataTransfer.setData(fileType, JSON.stringify(files.map(f => ({ id: f.id, name: f.name, revision: f.revision, folderId: f.folderId }))))
    e.dataTransfer.effectAllowed = 'move'
    if (files.length > 1) {
      const badge = document.createElement('div')
      badge.textContent = t('bulk.dragCount', { n: files.length }, files.length)
      badge.className = 'fixed -top-40 start-0 px-2.5 py-1 rounded-md bg-inverted text-inverted text-sm font-medium shadow-md'
      document.body.appendChild(badge)
      e.dataTransfer.setDragImage(badge, -8, -8)
      setTimeout(() => badge.remove())
    }
  }

  function startFolder(e: DragEvent, id: string) {
    if (!e.dataTransfer) return
    e.dataTransfer.setData(folderType, id)
    e.dataTransfer.effectAllowed = 'move'
    draggedFolder.value = id
  }

  function end() {
    draggedFolder.value = null
  }

  function accepts(e: DragEvent, destination: string | null) {
    const types = e.dataTransfer?.types ?? []
    if (types.includes(fileType)) return true
    const id = draggedFolder.value
    if (!types.includes(folderType) || !id) return false
    if (destination && subtree(id).has(destination)) return false
    return byId.value.get(id)?.parentId !== destination
  }

  function over(e: DragEvent, destination: string | null) {
    if (!accepts(e, destination)) return false
    e.preventDefault()
    e.dataTransfer!.dropEffect = 'move'
    return true
  }

  async function drop(e: DragEvent, destination: string | null) {
    const name = destination ? byId.value.get(destination)?.name ?? '' : t('files.title')
    const fileJson = e.dataTransfer?.getData(fileType)
    const folderId = e.dataTransfer?.getData(folderType) || null
    draggedFolder.value = null
    try {
      if (fileJson) {
        const files = (JSON.parse(fileJson) as DraggedFile[]).filter(f => f.folderId !== destination)
        const [file] = files
        if (!file) return
        if (files.length === 1) {
          movedFile.value = await api<FileDetail>(`/api/v1/files/${file.id}/move`, { method: 'POST', body: { folderId: destination, revision: file.revision } })
          toast.add({ title: t('move.moved', { name }), description: file.name, color: 'success', icon: 'i-lucide-check' })
          return
        }
        const result = await api<BulkResult>('/api/v1/files/bulk', { method: 'POST', body: { action: 'move', ids: files.map(f => f.id), folderId: destination } })
        movedMany.value++
        await refresh().catch(() => {})
        bulkToast(toast, t, result, t('move.moved', { name }), t('bulk.files', { n: result.succeeded }, result.succeeded))
      }
      else if (folderId) {
        const folder = byId.value.get(folderId)
        if (!folder || folder.parentId === destination) return
        await api(`/api/v1/folders/${folder.id}/move`, { method: 'POST', body: { folderId: destination, revision: folder.revision } })
        await refresh()
        toast.add({ title: t('move.moved', { name }), description: folder.name, color: 'success', icon: 'i-lucide-check' })
      }
    }
    catch (err) {
      toast.add({ title: t('move.error'), description: problemMessage(err), color: 'error', icon: 'i-lucide-circle-alert' })
      failed.value++
      await refresh().catch(() => {})
    }
  }

  return { startFile, startFolder, end, over, drop, movedFile, movedMany, failed }
}
