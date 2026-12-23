import { api } from '../../lib/api'

type FileChangeKind = 'staged' | 'unstaged' | 'untracked' | 'conflicted'

export interface FileChange {
  path: string
  originalPath: string | null
  indexStatus: string
  worktreeStatus: string
  kind: FileChangeKind
  isNestedRepository?: boolean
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

export interface BranchInfo {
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

export interface RemoteBranchInfo {
  name: string
  remote: string
  shortName: string
  hasLocal: boolean
}

export interface BranchList {
  current: string | null
  local: BranchInfo[]
  remote: RemoteBranchInfo[]
  defaultBase?: string | null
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

export type FileDiffKind = 'file' | 'nestedRepository' | 'directory' | 'symlink'

export interface FileDiff {
  path: string
  oldPath: string | null
  binary: boolean
  tooLarge: boolean
  untracked: boolean
  patch: string
  lines: number
  kind?: FileDiffKind
}

export interface CommitMessageSuggestion {
  message: string
  fileCount: number
  fromStaged: boolean
}

export interface MergePreview {
  sourceBranch: string
  targetBranch: string
  canMerge: boolean
  hasConflicts: boolean
  alreadyUpToDate: boolean
  targetDirty: boolean
  aheadCommits: number
  behindCommits: number
  conflictingFiles: string[]
  detail?: string | null
}

export interface CleanupResult {
  removedWorktreePath: string | null
  deletedBranch: string | null
  worktreeRemoved: boolean
  branchDeleted: boolean
}

export interface MergeResult {
  sourceBranch: string
  targetBranch: string
  headSha: string
  alreadyUpToDate: boolean
  output: string
  cleanup?: CleanupResult | null
}

export interface SyncResult {
  branch: string
  baseBranch: string
  strategy: string
  headSha: string
  alreadyUpToDate: boolean
  output: string
}

export interface CommitInfo {
  sha: string
  shortSha: string
  subject: string
  author: string
  committedAt: number
  isMerge: boolean
}

export interface RevertResult {
  revertedSha: string
  newHeadSha: string
  summary: string
  output: string
}

export interface TicketDiffStats {
  filesChanged: number
  linesAdded: number | null
  linesRemoved: number | null
  /** Git repositories inside the workspace. They have their own history, so they are not counted as changed files. */
  nestedRepositories?: number
}

export type WorkspaceFileChangeStatus =
  | 'added'
  | 'modified'
  | 'deleted'
  | 'renamed'
  | 'copied'
  | 'untracked'
  | 'conflicted'

export interface WorkspaceFileChangeDto {
  path: string
  oldPath: string | null
  status: WorkspaceFileChangeStatus
  kind: FileDiffKind
  untracked: boolean
  staged: boolean
  unstaged: boolean
  binary: boolean
  tooLarge: boolean
  contentOmitted: boolean
  additions: number
  deletions: number
  oldContent: string | null
  newContent: string | null
}

export interface WorkspaceChangesDto {
  mode: DiffMode
  baseRef: string
  mergeBaseSha: string | null
  headSha: string | null
  generation: number
  totalFiles: number
  totalAdditions: number
  totalDeletions: number
  contentBudgetBytes: number
  contentUsedBytes: number
  files: WorkspaceFileChangeDto[]
}

export interface GetTicketChangesOptions {
  mode?: DiffMode
  base?: string
  includeContent?: boolean
  paths?: readonly string[]
  force?: boolean
  signal?: AbortSignal
}

const ticketWorkflow = (id: string) => `/api/tickets/${encodeURIComponent(id)}/workflow`
const base = (projectId: string, ticketId?: string) => (ticketId ? `${ticketWorkflow(ticketId)}/git` : `/api/projects/${encodeURIComponent(projectId)}/git`)

export const gitStatus = (projectId: string, ticketId?: string, signal?: AbortSignal) =>
  api<WorkingTreeStatus>(`${base(projectId, ticketId)}/status`, { signal })

export const gitBranches = (projectId: string, ticketId?: string) => api<BranchList>(`${base(projectId, ticketId)}/branches`)

export const gitFetch = (projectId: string) => api<WorkingTreeStatus>(`${base(projectId)}/fetch`, { method: 'POST' })

export const gitSwitch = (projectId: string, branch: string, fromRemote?: string) =>
  api<WorkingTreeStatus>(`${base(projectId)}/switch`, { method: 'POST', body: { branch, fromRemote: fromRemote ?? null } })

export const gitStage = (projectId: string, paths: string[], ticketId?: string) =>
  api<WorkingTreeStatus>(`${base(projectId, ticketId)}/stage`, { method: 'POST', body: { paths } })

export const gitUnstage = (projectId: string, paths: string[], ticketId?: string) =>
  api<WorkingTreeStatus>(`${base(projectId, ticketId)}/unstage`, { method: 'POST', body: { paths } })

export const gitGenerateCommitMessage = (
  projectId: string,
  options?: { ticketId?: string; ticketKey?: string; ticketTitle?: string },
) =>
  api<CommitMessageSuggestion>(`${base(projectId, options?.ticketId)}/commit-message`, {
    method: 'POST',
    body: options?.ticketId
      ? {}
      : {
          ticketKey: options?.ticketKey ?? null,
          ticketTitle: options?.ticketTitle ?? null,
        },
  })

export const gitPublishPreview = (projectId: string, ticketId?: string) => api<PublishPreview>(`${base(projectId, ticketId)}/publish/preview`)

export const gitPush = (projectId: string, acknowledgeSecrets: boolean, previewToken?: string | null) =>
  api<{ branch: string; remote: string; output: string }>(`${base(projectId)}/push`, {
    method: 'POST',
    body: previewToken ? { remote: null, acknowledgeSecrets, previewToken } : { remote: null, acknowledgeSecrets },
  })

export const gitCommitStaged = (projectId: string, message: string) =>
  api<{ sha: string; summary: string; hookOutput: string }>(`${base(projectId)}/commit`, {
    method: 'POST',
    body: { message, paths: null, stagedOnly: true },
  })

export const gitMergePreview = (projectId: string, sourceBranch: string, ticketId?: string, signal?: AbortSignal) => {
  const url = ticketId
    ? `${base(projectId, ticketId)}/merge/preview`
    : `${base(projectId)}/merge/preview?source=${encodeURIComponent(sourceBranch)}`
  return api<MergePreview>(url, { signal })
}

export const gitMerge = (
  projectId: string,
  sourceBranch: string,
  ticketId?: string,
  options?: { cleanupAfterMerge?: boolean; deleteBranch?: boolean },
) =>
  api<MergeResult>(`${base(projectId, ticketId)}/merge`, {
    method: 'POST',
    body: ticketId
      ? options?.cleanupAfterMerge
        ? { cleanupAfterMerge: true, deleteBranch: options.deleteBranch ?? true }
        : {}
      : { sourceBranch },
  })

export const gitCleanupWorkspace = (projectId: string, ticketId: string, deleteBranch = true) =>
  api<CleanupResult>(`${base(projectId, ticketId)}/cleanup`, {
    method: 'POST',
    body: { deleteBranch },
  })

export const gitSyncBranch = (
  projectId: string,
  options: { ticketId?: string; baseBranch?: string | null; strategy?: 'merge' | 'rebase'; fetch?: boolean } = {},
) =>
  api<SyncResult>(`${base(projectId, options.ticketId)}/sync`, {
    method: 'POST',
    body: {
      baseBranch: options.baseBranch ?? null,
      strategy: options.strategy ?? 'merge',
      fetch: options.fetch ?? true,
    },
  })

export const gitListCommits = (projectId: string, ticketId?: string, limit = 10, signal?: AbortSignal) => {
  const q = new URLSearchParams({ limit: String(limit) })
  return api<CommitInfo[]>(`${base(projectId, ticketId)}/commits?${q.toString()}`, { signal })
}

export const gitRevertCommit = (projectId: string, sha: string, ticketId?: string) =>
  api<RevertResult>(`${base(projectId, ticketId)}/revert`, {
    method: 'POST',
    body: { sha },
  })

export const gitDiff = (projectId: string, mode: DiffMode, baseRef?: string, ticketId?: string, signal?: AbortSignal) => {
  const q = new URLSearchParams({ mode })

  if (baseRef) {
    q.set('base', baseRef)
  }

  return api<DiffSummary>(`${base(projectId, ticketId)}/diff?${q.toString()}`, { signal })
}

export const gitFileDiff = (
  projectId: string,
  mode: DiffMode,
  path: string,
  baseRef?: string,
  ticketId?: string,
  options?: { force?: boolean; signal?: AbortSignal },
) => {
  const q = new URLSearchParams({ mode, path })

  if (baseRef) {
    q.set('base', baseRef)
  }

  if (options?.force) {
    q.set('force', 'true')
  }

  return api<FileDiff>(`${ticketId ? ticketWorkflow(ticketId) + '/diff' : base(projectId) + '/diff/file'}?${q.toString()}`, {
    signal: options?.signal,
  })
}

function buildChangesQueryString(opts?: GetTicketChangesOptions): string {
  const q = new URLSearchParams()
  q.set('mode', opts?.mode ?? 'current')

  if (opts?.base) {
    q.set('base', opts.base)
  }

  if (opts?.includeContent !== undefined) {
    q.set('includeContent', String(opts.includeContent))
  }

  if (opts?.paths && opts.paths.length > 0) {
    for (const path of opts.paths) {
      q.append('paths', path)
    }
  }

  if (opts?.force) {
    q.set('force', 'true')
  }

  return q.toString()
}

/** Every changed file of a ticket with its old and new text, in one request. */
export const getTicketChanges = (ticketId: string, opts?: GetTicketChangesOptions) =>
  api<WorkspaceChangesDto>(`${ticketWorkflow(ticketId)}/git/changes?${buildChangesQueryString(opts)}`, { signal: opts?.signal })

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

export function normalizeRepoPathKey(path: string): string {
  return path.replace(/\\/g, '/').replace(/\/+$/, '')
}
