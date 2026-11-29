const fileType = 'application/x-tessra-file'
const folderType = 'application/x-tessra-folder'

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
  const failed = useState('drag-move-failed', () => 0)

  function startFile(e: DragEvent, file: DraggedFile) {
    if (!e.dataTransfer) return
    e.dataTransfer.setData(fileType, JSON.stringify({ id: file.id, name: file.name, revision: file.revision, folderId: file.folderId }))
    e.dataTransfer.effectAllowed = 'move'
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
        const file = JSON.parse(fileJson) as DraggedFile
        if (file.folderId === destination) return
        movedFile.value = await api<FileDetail>(`/api/v1/files/${file.id}/move`, { method: 'POST', body: { folderId: destination, revision: file.revision } })
        toast.add({ title: t('move.moved', { name }), description: file.name, color: 'success', icon: 'i-lucide-check' })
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

  return { startFile, startFolder, end, over, drop, movedFile, failed }
}
