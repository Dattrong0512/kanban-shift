import { api } from '../../lib/api'

export interface FileEntry {
  name: string
  path: string
  kind: 'file' | 'folder' | 'link'
  size: number
  ignored: boolean
}

export interface FileListResponse {
  entries: FileEntry[]
}

export interface FileFindResponse {
  paths: string[]
  truncated: boolean
}

export interface FileContentResponse {
  path: string
  content: string | null
  hash: string
  size: number
  binary: boolean
  tooLarge: boolean
  eol: 'lf' | 'crlf' | 'mixed'
}

export interface FileSaveResponse {
  hash: string
}

export interface FileHashesResponse {
  hashes: Record<string, string | null>
}

const filesBase = (projectId: string, checkoutId: string) =>
  `/api/projects/${encodeURIComponent(projectId)}/git/checkouts/${encodeURIComponent(checkoutId)}/files`

export const listDirectory = (projectId: string, checkoutId: string, path = '', signal?: AbortSignal) =>
  api<FileListResponse>(`${filesBase(projectId, checkoutId)}?path=${encodeURIComponent(path)}`, { signal })

export const findFiles = (projectId: string, checkoutId: string, q: string, limit = 50, signal?: AbortSignal) => {
  const params = new URLSearchParams({ q, limit: String(limit) })
  return api<FileFindResponse>(`${filesBase(projectId, checkoutId)}/find?${params.toString()}`, { signal })
}

export const readFileContent = (projectId: string, checkoutId: string, path: string, signal?: AbortSignal) =>
  api<FileContentResponse>(`${filesBase(projectId, checkoutId)}/content?path=${encodeURIComponent(path)}`, { signal })

export const saveFileContent = (
  projectId: string,
  checkoutId: string,
  body: { path: string; content: string; expectedHash: string },
) => api<FileSaveResponse>(`${filesBase(projectId, checkoutId)}/save`, { method: 'POST', body })

export const createFileOrFolder = (projectId: string, checkoutId: string, path: string, folder: boolean) =>
  api<void>(`${filesBase(projectId, checkoutId)}/create`, { method: 'POST', body: { path, folder } })

export const renameEntry = (projectId: string, checkoutId: string, path: string, to: string) =>
  api<void>(`${filesBase(projectId, checkoutId)}/rename`, { method: 'POST', body: { path, to } })

export const deleteEntries = (projectId: string, checkoutId: string, paths: string[]) =>
  api<void>(`${filesBase(projectId, checkoutId)}/delete`, { method: 'POST', body: { paths } })

export const getFileHashes = (projectId: string, checkoutId: string, paths: string[], signal?: AbortSignal) =>
  api<FileHashesResponse>(`${filesBase(projectId, checkoutId)}/hashes`, {
    method: 'POST',
    body: { paths },
    signal,
  })
