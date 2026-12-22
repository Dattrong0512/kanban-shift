import { ApiError, api } from '../../lib/api'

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
  patch: string | null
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

export const getTicketDiff = (ticketId: string, mode: DiffMode = 'current', baseRef?: string, signal?: AbortSignal) =>
  gitDiff('', mode, baseRef, ticketId, signal)

export const getTicketFileDiff = (
  ticketId: string,
  mode: DiffMode,
  path: string,
  baseRef?: string,
  options?: { force?: boolean; signal?: AbortSignal },
) => gitFileDiff('', mode, path, baseRef, ticketId, options)

function mapStatusCodeToWorkspaceStatus(code: string, untracked: boolean): WorkspaceFileChangeStatus {
  if (untracked) {
    return 'untracked'
  }

  const upper = code.trim().toUpperCase()

  if (upper.startsWith('A')) {
    return 'added'
  }

  if (upper.startsWith('D')) {
    return 'deleted'
  }

  if (upper.startsWith('R')) {
    return 'renamed'
  }

  if (upper.startsWith('C')) {
    return 'copied'
  }

  if (upper.startsWith('U')) {
    return 'conflicted'
  }

  return 'modified'
}

function isValidWorkspaceChangesDto(value: unknown): value is WorkspaceChangesDto {
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    return false
  }

  const candidate = value as Partial<WorkspaceChangesDto>
  return Array.isArray(candidate.files) && typeof candidate.baseRef === 'string'
}

function countPatchDelta(patch: string): { additions: number; deletions: number } {
  let additions = 0
  let deletions = 0
  let inHunk = false

  for (const line of patch.split(/\r?\n/)) {
    if (line.startsWith('@@ ')) {
      inHunk = true
      continue
    }

    if (line.startsWith('diff --git ')) {
      inHunk = false
      continue
    }

    if (!inHunk) {
      continue
    }

    if (line.startsWith('+')) {
      additions += 1
    } else if (line.startsWith('-')) {
      deletions += 1
    }
  }

  return { additions, deletions }
}

function isAbortError(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError'
}

async function runWithConcurrency<T, R>(
  items: readonly T[],
  limit: number,
  worker: (item: T) => Promise<R>,
): Promise<R[]> {
  const results = new Array<R>(items.length)
  let nextIndex = 0

  const runWorker = async () => {
    while (nextIndex < items.length) {
      const current = nextIndex
      nextIndex += 1
      results[current] = await worker(items[current]!)
    }
  }

  const workers = Array.from({ length: Math.min(limit, items.length) }, () => runWorker())
  await Promise.all(workers)
  return results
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

async function buildFallbackWorkspaceChanges(
  fetchSummary: () => Promise<DiffSummary>,
  fetchStatus: () => Promise<WorkingTreeStatus | null>,
  fetchFileDiff: (path: string) => Promise<FileDiff>,
  opts?: GetTicketChangesOptions,
): Promise<WorkspaceChangesDto> {
  const mode: DiffMode = opts?.mode ?? 'current'
  const [summary, workingStatus] = await Promise.all([
    fetchSummary(),
    fetchStatus().catch(() => null),
  ])

  const pathFilter =
    opts?.paths && opts.paths.length > 0
      ? new Set(opts.paths.map((p) => normalizeRepoPathKey(p).toLowerCase()))
      : null

  const statusByPath = new Map<string, { staged: boolean; unstaged: boolean; conflicted: boolean }>()

  if (workingStatus) {
    for (const entry of workingStatus.files) {
      const key = normalizeRepoPathKey(entry.path).toLowerCase()
      const prev = statusByPath.get(key) ?? { staged: false, unstaged: false, conflicted: false }

      if (entry.kind === 'staged') {
        prev.staged = true
      } else if (entry.kind === 'unstaged') {
        prev.unstaged = true
      } else if (entry.kind === 'conflicted') {
        prev.conflicted = true
      }

      statusByPath.set(key, prev)
    }
  }

  const candidates: Array<{
    path: string
    oldPath: string | null
    status: WorkspaceFileChangeStatus
    untracked: boolean
    additions: number
    deletions: number
    binary: boolean
  }> = []
  const seen = new Set<string>()

  for (const file of summary.files ?? []) {
    const key = normalizeRepoPathKey(file.path).toLowerCase()

    if (pathFilter && !pathFilter.has(key)) {
      continue
    }

    if (seen.has(key)) {
      continue
    }

    seen.add(key)
    const flags = statusByPath.get(key)
    candidates.push({
      path: file.path,
      oldPath: file.oldPath,
      status: flags?.conflicted ? 'conflicted' : mapStatusCodeToWorkspaceStatus(file.status, false),
      untracked: false,
      additions: file.additions,
      deletions: file.deletions,
      binary: file.binary,
    })
  }

  for (const untrackedPath of summary.untracked ?? []) {
    const key = normalizeRepoPathKey(untrackedPath).toLowerCase()

    if (pathFilter && !pathFilter.has(key)) {
      continue
    }

    if (seen.has(key)) {
      continue
    }

    seen.add(key)
    candidates.push({
      path: untrackedPath,
      oldPath: null,
      status: 'untracked',
      untracked: true,
      additions: 0,
      deletions: 0,
      binary: false,
    })
  }

  const includeContent = opts?.includeContent !== false
  let contentUsedBytes = 0

  const files = await runWithConcurrency(candidates, 6, async (candidate) => {
    const key = normalizeRepoPathKey(candidate.path).toLowerCase()
    const flags = statusByPath.get(key)
    let fileDiff: FileDiff | null = null

    if (includeContent && !candidate.binary) {
      try {
        fileDiff = await fetchFileDiff(candidate.path)
      } catch (error) {
        if (isAbortError(error)) {
          throw error
        }

        fileDiff = null
      }
    }

    const patch = fileDiff?.patch ?? null

    if (patch) {
      contentUsedBytes += patch.length
    }

    let additions = candidate.additions
    let deletions = candidate.deletions

    if (candidate.untracked && patch) {
      const delta = countPatchDelta(patch)
      additions = delta.additions
      deletions = delta.deletions
    }

    const tooLarge = Boolean(fileDiff?.tooLarge)
    return {
      path: candidate.path,
      oldPath: fileDiff?.oldPath ?? candidate.oldPath,
      status: candidate.status,
      kind: fileDiff?.kind ?? 'file',
      untracked: candidate.untracked,
      staged: Boolean(flags?.staged),
      unstaged: Boolean(flags?.unstaged) || candidate.untracked,
      binary: candidate.binary || Boolean(fileDiff?.binary),
      tooLarge,
      contentOmitted: tooLarge || (!includeContent && !candidate.binary),
      additions,
      deletions,
      oldContent: null,
      newContent: null,
      patch,
    } satisfies WorkspaceFileChangeDto
  })

  let totalAdditions = 0
  let totalDeletions = 0

  for (const file of files) {
    totalAdditions += file.additions
    totalDeletions += file.deletions
  }

  return {
    mode,
    baseRef: summary.baseRef ?? opts?.base ?? 'HEAD',
    mergeBaseSha: summary.mergeBase ?? null,
    headSha: workingStatus?.headSha ?? null,
    generation: 0,
    totalFiles: files.length,
    totalAdditions,
    totalDeletions,
    contentBudgetBytes: 8 * 1024 * 1024,
    contentUsedBytes,
    files,
  }
}

/**
 * Fetches batched multi-file workspace changes for a ticket via `GET /api/tickets/{ticketId}/workflow/git/changes`.
 * Gracefully falls back to legacy `getTicketDiff` + `getTicketFileDiff` when talking to an older server or mock.
 */
export async function getTicketChanges(
  ticketId: string,
  opts?: GetTicketChangesOptions,
): Promise<WorkspaceChangesDto> {
  const mode: DiffMode = opts?.mode ?? 'current'
  const query = buildChangesQueryString(opts)

  try {
    const response = await api<WorkspaceChangesDto>(`${ticketWorkflow(ticketId)}/git/changes?${query}`, {
      signal: opts?.signal,
    })

    if (isValidWorkspaceChangesDto(response)) {
      return response
    }
  } catch (error) {
    if (isAbortError(error) || opts?.signal?.aborted) {
      throw error
    }

    if (error instanceof ApiError && error.status !== 404 && error.status !== 405 && error.status !== 501) {
      throw error
    }
  }

  return buildFallbackWorkspaceChanges(
    () => getTicketDiff(ticketId, mode, opts?.base, opts?.signal),
    () => gitStatus('', ticketId, opts?.signal),
    (path) => getTicketFileDiff(ticketId, mode, path, opts?.base, { force: opts?.force, signal: opts?.signal }),
    opts,
  )
}

/** Fetches batched multi-file workspace changes for a project checkout via `GET /api/projects/{projectId}/git/changes`. */
export async function getProjectChanges(
  projectId: string,
  opts?: GetTicketChangesOptions,
): Promise<WorkspaceChangesDto> {
  const mode: DiffMode = opts?.mode ?? 'current'
  const query = buildChangesQueryString(opts)

  try {
    const response = await api<WorkspaceChangesDto>(`${base(projectId)}/changes?${query}`, {
      signal: opts?.signal,
    })

    if (isValidWorkspaceChangesDto(response)) {
      return response
    }
  } catch (error) {
    if (isAbortError(error) || opts?.signal?.aborted) {
      throw error
    }

    if (error instanceof ApiError && error.status !== 404 && error.status !== 405 && error.status !== 501) {
      throw error
    }
  }

  return buildFallbackWorkspaceChanges(
    () => gitDiff(projectId, mode, opts?.base, undefined, opts?.signal),
    () => gitStatus(projectId, undefined, opts?.signal),
    (path) => gitFileDiff(projectId, mode, path, opts?.base, undefined, { force: opts?.force, signal: opts?.signal }),
    opts,
  )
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

export function normalizeRepoPathKey(path: string): string {
  return path.replace(/\\/g, '/').replace(/\/+$/, '')
}
