import { useCallback } from 'react'
import { ApiError, apiErrorMessage } from '../../lib/api'
import { createStore, useStore } from '../../lib/store'
import { getFileHashes, readFileContent, saveFileContent } from './filesApi'

export interface OpenEditorFile {
  key: string
  projectId: string
  checkoutId: string
  path: string
  loading: boolean
  loadError: string | null
  saving: boolean
  saveError: string | null
  content: string
  draft: string
  dirty: boolean
  hash: string
  diskHash: string | null
  diskContent: string | null
  size: number
  binary: boolean
  tooLarge: boolean
  eol: 'lf' | 'crlf' | 'mixed'
  changedOnDisk: boolean
  deletedOnDisk: boolean
  compareOpen: boolean
}

export interface EditorStoreState {
  files: Record<string, OpenEditorFile>
}

export function editorFileKey(projectId: string, checkoutId: string, path: string): string {
  return `${projectId}:${checkoutId}:${path}`
}

const editorStore = createStore<EditorStoreState>({ files: {} })

function emptyFile(projectId: string, checkoutId: string, path: string): OpenEditorFile {
  return {
    key: editorFileKey(projectId, checkoutId, path),
    projectId,
    checkoutId,
    path,
    loading: true,
    loadError: null,
    saving: false,
    saveError: null,
    content: '',
    draft: '',
    dirty: false,
    hash: '',
    diskHash: null,
    diskContent: null,
    size: 0,
    binary: false,
    tooLarge: false,
    eol: 'lf',
    changedOnDisk: false,
    deletedOnDisk: false,
    compareOpen: false,
  }
}

function patchFile(key: string, updater: (file: OpenEditorFile) => OpenEditorFile): void {
  editorStore.setState((prev) => {
    const existing = prev.files[key]

    if (!existing) {
      return prev
    }

    const next = updater(existing)

    if (Object.is(next, existing)) {
      return prev
    }

    return {
      files: {
        ...prev.files,
        [key]: next,
      },
    }
  })
}

export function getEditorFile(projectId: string, checkoutId: string, path: string): OpenEditorFile | null {
  return editorStore.getState().files[editorFileKey(projectId, checkoutId, path)] ?? null
}

export async function openEditorFile(
  projectId: string,
  checkoutId: string,
  path: string,
  options: { force?: boolean } = {},
): Promise<void> {
  const key = editorFileKey(projectId, checkoutId, path)
  const existing = editorStore.getState().files[key]

  if (existing && !options.force && !existing.loadError) {
    return
  }

  editorStore.setState((prev) => ({
    files: {
      ...prev.files,
      [key]: existing
        ? { ...existing, loading: true, loadError: null }
        : emptyFile(projectId, checkoutId, path),
    },
  }))

  try {
    const result = await readFileContent(projectId, checkoutId, path)
    const text = result.content ?? ''
    patchFile(key, (current) => ({
      ...current,
      loading: false,
      loadError: null,
      content: text,
      draft: current.dirty && !options.force ? current.draft : text,
      dirty: current.dirty && !options.force ? current.draft !== text : false,
      hash: result.hash,
      diskHash: null,
      diskContent: null,
      size: result.size,
      binary: result.binary,
      tooLarge: result.tooLarge,
      eol: result.eol,
      changedOnDisk: false,
      deletedOnDisk: false,
      compareOpen: false,
    }))
  } catch (err: unknown) {
    patchFile(key, (current) => ({
      ...current,
      loading: false,
      loadError: apiErrorMessage(err, 'Could not load file.'),
    }))
  }
}

export function updateDraft(projectId: string, checkoutId: string, path: string, draft: string): void {
  const key = editorFileKey(projectId, checkoutId, path)
  patchFile(key, (file) => {
    if (file.draft === draft) {
      return file
    }

    return {
      ...file,
      draft,
      dirty: draft !== file.content,
      saveError: null,
    }
  })
}

export async function saveEditorFile(projectId: string, checkoutId: string, path: string): Promise<boolean> {
  const key = editorFileKey(projectId, checkoutId, path)
  const file = editorStore.getState().files[key]

  if (!file || file.loading || file.saving || file.binary || file.tooLarge) {
    return false
  }

  const submittedDraft = file.draft
  const expectedHash = file.hash
  patchFile(key, (current) => ({ ...current, saving: true, saveError: null }))

  try {
    const saved = await saveFileContent(projectId, checkoutId, {
      path,
      content: submittedDraft,
      expectedHash,
    })

    patchFile(key, (current) => ({
      ...current,
      saving: false,
      saveError: null,
      content: submittedDraft,
      dirty: current.draft !== submittedDraft,
      hash: saved.hash,
      diskHash: null,
      diskContent: null,
      changedOnDisk: false,
      deletedOnDisk: false,
      compareOpen: false,
    }))
    return true
  } catch (err: unknown) {
    if (err instanceof ApiError && err.status === 409 && err.code === 'file_changed') {
      const currentHash = typeof err.data?.currentHash === 'string' ? err.data.currentHash : null
      patchFile(key, (current) => ({
        ...current,
        saving: false,
        saveError: 'This file changed on disk. Choose Compare, Reload, or Keep mine.',
        changedOnDisk: true,
        diskHash: currentHash ?? current.diskHash,
      }))
      return false
    }

    patchFile(key, (current) => ({
      ...current,
      saving: false,
      saveError: apiErrorMessage(err, 'Could not save file.'),
    }))
    return false
  }
}

export async function reloadFromDisk(projectId: string, checkoutId: string, path: string): Promise<void> {
  const key = editorFileKey(projectId, checkoutId, path)
  patchFile(key, (current) => ({ ...current, loading: true, loadError: null, saveError: null }))

  try {
    const result = await readFileContent(projectId, checkoutId, path)
    const text = result.content ?? ''
    patchFile(key, (current) => ({
      ...current,
      loading: false,
      loadError: null,
      content: text,
      draft: text,
      dirty: false,
      hash: result.hash,
      diskHash: null,
      diskContent: null,
      size: result.size,
      binary: result.binary,
      tooLarge: result.tooLarge,
      eol: result.eol,
      changedOnDisk: false,
      deletedOnDisk: false,
      compareOpen: false,
    }))
  } catch (err: unknown) {
    patchFile(key, (current) => ({
      ...current,
      loading: false,
      loadError: apiErrorMessage(err, 'Could not reload file.'),
    }))
  }
}

export function keepMine(projectId: string, checkoutId: string, path: string): void {
  const key = editorFileKey(projectId, checkoutId, path)
  patchFile(key, (current) => ({
    ...current,
    hash: current.diskHash ?? current.hash,
    diskHash: null,
    diskContent: null,
    changedOnDisk: false,
    deletedOnDisk: false,
    compareOpen: false,
    saveError: null,
  }))
}

export async function toggleCompare(projectId: string, checkoutId: string, path: string): Promise<void> {
  const key = editorFileKey(projectId, checkoutId, path)
  const file = editorStore.getState().files[key]

  if (!file) {
    return
  }

  if (file.compareOpen) {
    patchFile(key, (current) => ({ ...current, compareOpen: false }))
    return
  }

  if (file.diskContent !== null) {
    patchFile(key, (current) => ({ ...current, compareOpen: true }))
    return
  }

  try {
    const result = await readFileContent(projectId, checkoutId, path)
    patchFile(key, (current) => ({
      ...current,
      diskContent: result.content ?? '',
      diskHash: result.hash,
      compareOpen: true,
    }))
  } catch (err: unknown) {
    patchFile(key, (current) => ({
      ...current,
      saveError: apiErrorMessage(err, 'Could not load the version on disk.'),
    }))
  }
}

export function handleDiskHashes(
  projectId: string,
  checkoutId: string,
  hashes: Readonly<Record<string, string | null>>,
): void {
  for (const [path, diskHash] of Object.entries(hashes)) {
    const key = editorFileKey(projectId, checkoutId, path)
    const file = editorStore.getState().files[key]

    if (!file || file.loading) {
      continue
    }

    if (diskHash === null) {
      patchFile(key, (current) => ({
        ...current,
        changedOnDisk: true,
        deletedOnDisk: true,
        diskHash: null,
      }))
      continue
    }

    if (diskHash === file.hash) {
      continue
    }

    if (file.dirty) {
      patchFile(key, (current) => ({
        ...current,
        changedOnDisk: true,
        deletedOnDisk: false,
        diskHash,
      }))
    } else {
      void reloadFromDisk(projectId, checkoutId, path)
    }
  }
}

export async function refreshOpenFileHashes(projectId: string, checkoutId: string): Promise<void> {
  const openPaths = Object.values(editorStore.getState().files)
    .filter((file) => file.projectId === projectId && file.checkoutId === checkoutId)
    .map((file) => file.path)

  if (openPaths.length === 0) {
    return
  }

  try {
    const response = await getFileHashes(projectId, checkoutId, openPaths)
    handleDiskHashes(projectId, checkoutId, response.hashes)
  } catch {
    // Ignore transient hash poll errors.
  }
}

export function closeEditorFile(projectId: string, checkoutId: string, path: string): void {
  const key = editorFileKey(projectId, checkoutId, path)
  editorStore.setState((prev) => {
    if (!(key in prev.files)) {
      return prev
    }

    const next = { ...prev.files }
    delete next[key]
    return { files: next }
  })
}

export function useEditorFile(projectId: string, checkoutId: string, path: string): OpenEditorFile | null {
  const select = useCallback(
    (state: EditorStoreState) => state.files[editorFileKey(projectId, checkoutId, path)] ?? null,
    [projectId, checkoutId, path],
  )
  return useStore(editorStore, select)
}

/** Every open file by `editorFileKey`, for the marks on the tabs. */
export function useEditorFiles(): Record<string, OpenEditorFile> {
  return useStore(editorStore, (state) => state.files)
}

export function resetEditorStoreForTests(): void {
  editorStore.setState({ files: {} })
}
