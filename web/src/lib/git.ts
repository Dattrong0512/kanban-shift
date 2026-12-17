import { api } from './api'

type FileChangeKind = 'staged' | 'unstaged' | 'untracked' | 'conflicted'

export interface FileChange {
  path: string
  originalPath: string | null
  indexStatus: string
  worktreeStatus: string
  kind: FileChangeKind
}

export interface WorkingTreeStatus {
  branch: string | null
  detached: boolean
  headSha: string | null
  upstream: string | null
  ahead: number
  behind: number
  hasCommits: boolean
  hasRemote?: boolean
  files: FileChange[]
  lastFetchedAt: number | null
  hasTrackedChanges: boolean
  isClean: boolean
}

interface BranchInfo {
  name: string
  isCurrent: boolean
  upstream: string | null
  ahead: number
  behind: number
  upstreamGone: boolean
  worktreePath: string | null
  committedAt: number
  subject: string
}

interface RemoteBranchInfo {
  name: string
  remote: string
  shortName: string
  hasLocal: boolean
}

export interface BranchList {
  current: string | null
  local: BranchInfo[]
  remote: RemoteBranchInfo[]
}

export interface PublishPreview {
  branch: string
  remote: string
  hasUpstream: boolean
  remoteBranchExists: boolean
  commitsToPush: number
  command: string
  secretWarnings: string[]
  secretScanFailed?: boolean
  previewToken?: string
}

export type DiffMode = 'current' | 'base'

interface DiffFile {
  path: string
  oldPath: string | null
  status: string
  additions: number
  deletions: number
  binary: boolean
}

export interface DiffSummary {
  mode: DiffMode
  baseRef: string
  mergeBase: string | null
  files: DiffFile[]
  untracked: string[]
}

export interface FileDiff {
  path: string
  oldPath: string | null
  binary: boolean
  tooLarge: boolean
  untracked: boolean
  patch: string
  lines: number
}

const ticketWorkflow = (id: string) => `/api/tickets/${encodeURIComponent(id)}/workflow`
const base = (projectId: string, ticketId?: string) => ticketId ? `${ticketWorkflow(ticketId)}/git` : `/api/projects/${encodeURIComponent(projectId)}/git`

export const gitStatus = (projectId: string, ticketId?: string) => api<WorkingTreeStatus>(`${base(projectId, ticketId)}/status`)

export const gitBranches = (projectId: string) => api<BranchList>(`${base(projectId)}/branches`)

export const gitFetch = (projectId: string) => api<WorkingTreeStatus>(`${base(projectId)}/fetch`, { method: 'POST' })

export const gitSwitch = (projectId: string, branch: string, fromRemote?: string) =>
  api<WorkingTreeStatus>(`${base(projectId)}/switch`, { method: 'POST', body: { branch, fromRemote: fromRemote ?? null } })

export const gitPublishPreview = (projectId: string, ticketId?: string) => api<PublishPreview>(`${base(projectId, ticketId)}/publish/preview`)

export const gitPush = (projectId: string, acknowledgeSecrets: boolean, previewToken?: string | null) =>
  api<{ branch: string; remote: string; output: string }>(`${base(projectId)}/push`, {
    method: 'POST',
    body: previewToken ? { remote: null, acknowledgeSecrets, previewToken } : { remote: null, acknowledgeSecrets },
  })

export const gitCommit = (projectId: string, message: string, paths: string[]) =>
  api<{ sha: string; summary: string; hookOutput: string }>(`${base(projectId)}/commit`, { method: 'POST', body: { message, paths } })

export const gitDiff = (projectId: string, mode: DiffMode, baseRef?: string, ticketId?: string) => {
  const q = new URLSearchParams({ mode })

  if (baseRef) {
    q.set('base', baseRef)
  }

  return api<DiffSummary>(`${base(projectId, ticketId)}/diff?${q.toString()}`)
}

export const gitFileDiff = (projectId: string, mode: DiffMode, path: string, baseRef?: string, ticketId?: string) => {
  const q = new URLSearchParams({ mode, path })

  if (baseRef) {
    q.set('base', baseRef)
  }

  return api<FileDiff>(`${ticketId ? ticketWorkflow(ticketId) + '/diff' : base(projectId) + '/diff/file'}?${q.toString()}`)
}

/** Unique paths in a status, in display order: conflicted, staged, unstaged, untracked. */
export function changedPaths(status: WorkingTreeStatus): string[] {
  const order: FileChangeKind[] = ['conflicted', 'staged', 'unstaged', 'untracked']
  const seen = new Set<string>()
  const result: string[] = []

  for (const kind of order) {
    for (const f of status.files) {
      if (f.kind === kind && !seen.has(f.path)) {
        seen.add(f.path)
        result.push(f.path)
      }
    }
  }

  return result
}

/** Expands selected rename destination paths to include their original path so path-limited commits record the full rename. */
export function expandCommitPaths(status: WorkingTreeStatus, selected: string[]): string[] {
  const selectedSet = new Set(selected)
  const result = [...selected]
  const seen = new Set(selected)

  for (const f of status.files) {
    if (f.originalPath && (f.indexStatus === 'R' || f.worktreeStatus === 'R') && selectedSet.has(f.path) && !seen.has(f.originalPath)) {
      seen.add(f.originalPath)
      result.push(f.originalPath)
    }
  }

  return result
}
