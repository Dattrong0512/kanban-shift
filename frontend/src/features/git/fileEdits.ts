import { EditStateManager } from '@pierre/diffs/edit'
import { apiErrorMessage } from '../../lib/api'
import { createStore, useStore } from '../../lib/store'
import type { WorkspaceFileChangeDto } from './gitApi'

/** A file that the user edits in Changes. It stays until it is saved or canceled, also when another tab is open. */
export interface FileEdit {
  /** The file as it was when the edit started. The diff keeps showing this version. */
  base: WorkspaceFileChangeDto
  /** The text that the file on disk should hold now. */
  onDisk: string
  /** The line the user picked to start on. */
  line: number | undefined
  dirty: boolean
  saving: boolean
  error: string | null
}

/** Writes the text when the file still holds `expected`. Throws when it cannot. */
export type SaveFile = (path: string, expected: string, content: string) => Promise<void>

type Edits = ReadonlyMap<string, FileEdit>

const NO_EDITS: Edits = new Map()
const store = createStore<ReadonlyMap<string, Edits>>(new Map())
/** The edited text. It changes with every key, so it is not part of what the screen follows. */
const texts = new Map<string, string>()

export const editKey = (viewKey: string, path: string) => `${viewKey}\n${path}`

function setEdit(viewKey: string, path: string, change: (edit: FileEdit | undefined) => FileEdit | undefined): void {
  store.setState((prev) => {
    const edits = new Map(prev.get(viewKey) ?? NO_EDITS)
    const next = change(edits.get(path))

    if (next) {
      edits.set(path, next)
    } else {
      edits.delete(path)
    }

    return new Map(prev).set(viewKey, edits)
  })
}

const getEdit = (viewKey: string, path: string) => store.getState().get(viewKey)?.get(path)

export function useFileEdits(viewKey: string): Edits {
  return useStore(store, (all) => all.get(viewKey) ?? NO_EDITS)
}

/** Only existing text files. A deleted file has no lines to edit. */
export function canEditFile(file: WorkspaceFileChangeDto): boolean {
  return file.kind === 'file' && !file.binary && !file.tooLarge && !file.contentOmitted && file.newContent !== null && file.status !== 'conflicted'
}

export function startFileEdit(viewKey: string, file: WorkspaceFileChangeDto, line?: number): void {
  if (!canEditFile(file) || getEdit(viewKey, file.path)) {
    return
  }

  EditStateManager.clear('file-diff', editKey(viewKey, file.path))
  const onDisk = file.newContent ?? ''
  texts.set(editKey(viewKey, file.path), onDisk)
  setEdit(viewKey, file.path, () => ({ base: file, onDisk, line, dirty: false, saving: false, error: null }))
}

export function changeFileEdit(viewKey: string, path: string, text: string): void {
  const edit = getEdit(viewKey, path)

  if (!edit) {
    return
  }

  texts.set(editKey(viewKey, path), text)
  const dirty = text !== edit.onDisk

  if (dirty !== edit.dirty) {
    setEdit(viewKey, path, (current) => current && { ...current, dirty })
  }
}

export function cancelFileEdit(viewKey: string, path: string): void {
  setEdit(viewKey, path, () => undefined)
  texts.delete(editKey(viewKey, path))
}

/** Saves and ends the edit. When that fails, the edit stays and says why. */
export async function saveFileEdit(viewKey: string, path: string, save: SaveFile): Promise<void> {
  const edit = getEdit(viewKey, path)

  if (!edit || edit.saving) {
    return
  }

  const text = texts.get(editKey(viewKey, path)) ?? ''

  if (!edit.dirty) {
    cancelFileEdit(viewKey, path)
    return
  }

  setEdit(viewKey, path, (current) => current && { ...current, saving: true, error: null })

  try {
    await save(path, edit.onDisk, text)
    const typedMeanwhile = texts.get(editKey(viewKey, path)) !== text

    if (typedMeanwhile) {
      setEdit(viewKey, path, (current) => current && { ...current, onDisk: text, saving: false })
      return
    }

    saved.add(editKey(viewKey, path))
    cancelFileEdit(viewKey, path)
  } catch (error: unknown) {
    setEdit(viewKey, path, (current) => current && { ...current, saving: false, error: apiErrorMessage(error, `Could not save ${path}.`) })
  }
}

/** Edits that ended with a save. Their text stays on screen until the new diff arrives. */
const saved = new Set<string>()

export function takeSaved(viewKey: string, path: string): boolean {
  return saved.delete(editKey(viewKey, path))
}

/** For test isolation. */
export function resetFileEdits(): void {
  store.setState(new Map())
  texts.clear()
  saved.clear()
}
