import { api } from '../../lib/api'
import type { BranchList, MergePreview, PublishPreview, WorkingTreeStatus, WorkspaceChangesDto } from './gitApi'

/** One registered checkout of the project repository: the primary folder or a worktree. The server issues the id; it is never a path. */
export interface GitCheckout {
  id: string
  name: string
  path: string
  primary: boolean
  /** Null when HEAD is detached. */
  branch: string | null
  headSha: string | null
  /** The project's configured base branch is checked out here. */
  holdsBase: boolean
  ticketId: string | null
  ticketKey: string | null
  /** Why Git locked this worktree. */
  locked: string | null
  /** Who is writing here now, for example "An agent is working here." */
  busy: string | null
  /** The folder is gone but Git still lists it. */
  missing: boolean
}

export type CheckoutAction =
  | 'openMain' | 'track' | 'fetch' | 'pull' | 'push' | 'sync' | 'commit' | 'merge' | 'updateFromBase' | 'removeWorktree'

export interface ActionState {
  enabled: boolean
  /** Short reason when disabled. */
  reason: string | null
  /** The action that would fix it. */
  fix: CheckoutAction | null
}

export interface CheckoutState {
  pendingMergeHead?: string | null
  checkout: GitCheckout
  status: WorkingTreeStatus
  upstream: { name: string; gone: boolean } | null
  /** The remote branch a first push would create. */
  publishTo: string | null
  base: string | null
  /** The branch is already contained in the base, with or without a push. */
  merged: boolean
  actions: Record<CheckoutAction, ActionState>
}

/** Pull then push, exactly as they would run now. The token is refused once either side moved. */
export interface SyncPreview {
  upstream: string
  incoming: number
  outgoing: number
  diverged: boolean
  token: string
}

export interface CommitResult {
  sha: string
  state: CheckoutState
  /** The commit succeeded but the push that followed did not. */
  pushError: string | null
}

const base = (projectId: string, checkoutId?: string) =>
  `/api/projects/${encodeURIComponent(projectId)}/git/checkouts${checkoutId ? `/${encodeURIComponent(checkoutId)}` : ''}`

const post = <T>(projectId: string, checkoutId: string, action: string, body: unknown = {}) =>
  api<T>(`${base(projectId, checkoutId)}/${action}`, { method: 'POST', body })

export const listCheckouts = (projectId: string, signal?: AbortSignal) => api<GitCheckout[]>(base(projectId), { signal })

export const getCheckout = (projectId: string, checkoutId: string, signal?: AbortSignal) =>
  api<CheckoutState>(base(projectId, checkoutId), { signal })

/** mode: the uncommitted files, or the whole branch against its base. */
export const getCheckoutChanges = (projectId: string, checkoutId: string, mode: 'current' | 'base', signal?: AbortSignal) =>
  api<WorkspaceChangesDto>(`${base(projectId, checkoutId)}/changes?mode=${mode}`, { signal })

export const fetchCheckout = (projectId: string, checkoutId: string) => post<CheckoutState>(projectId, checkoutId, 'fetch')

/** Fast-forward only; stops when both sides moved. */
export const pullCheckout = (projectId: string, checkoutId: string) => post<CheckoutState>(projectId, checkoutId, 'pull')

export const stagePaths = (projectId: string, checkoutId: string, paths: string[]) =>
  post<CheckoutState>(projectId, checkoutId, 'stage', { paths })

export const unstagePaths = (projectId: string, checkoutId: string, paths: string[]) =>
  post<CheckoutState>(projectId, checkoutId, 'unstage', { paths })

/** Restores tracked files from the index and moves new files to the Recycle Bin. */
/** `includeStaged` takes the files back to the last commit; otherwise staged changes stay. */
export const discardPaths = (projectId: string, checkoutId: string, paths: string[], includeStaged: boolean) =>
  post<CheckoutState>(projectId, checkoutId, 'discard', { paths, includeStaged })

/** Writes an edited file. Refused when the file no longer holds `expected`. Both texts use LF; the file keeps its own line endings. */
export const saveFile = (projectId: string, checkoutId: string, path: string, expected: string, content: string) =>
  post<CheckoutState>(projectId, checkoutId, 'save-file', { paths: [path], expected, content })

/** The index.lock of a checkout. */
export interface IndexLock {
  exists: boolean
  ageSeconds: number
  /** Why it cannot be removed now; null when it can. */
  reason: string | null
}

export const getIndexLock = (projectId: string, checkoutId: string) => api<IndexLock>(`${base(projectId, checkoutId)}/lock`)

export const removeIndexLock = (projectId: string, checkoutId: string) => post<CheckoutState>(projectId, checkoutId, 'remove-lock')

export const commitCheckout = (
  projectId: string,
  checkoutId: string,
  body: { message: string; amendHead?: string; scope: 'staged' | 'all'; push: boolean; acknowledgeSecrets?: boolean; previewToken?: string | null },
) => post<CommitResult>(projectId, checkoutId, 'commit', body)

export const previewPush = (projectId: string, checkoutId: string) => api<PublishPreview>(`${base(projectId, checkoutId)}/push/preview`)

export const pushCheckout = (projectId: string, checkoutId: string, body: { acknowledgeSecrets: boolean; previewToken: string | null }) =>
  post<CheckoutState>(projectId, checkoutId, 'push', body)

export const previewSync = (projectId: string, checkoutId: string) => api<SyncPreview>(`${base(projectId, checkoutId)}/sync/preview`)

export const syncCheckout = (projectId: string, checkoutId: string, token: string) =>
  post<CheckoutState>(projectId, checkoutId, 'sync', { token })

/** remoteBranch: an existing remote branch such as "origin/feature/123". Nothing is pushed. */
export const trackBranch = (projectId: string, checkoutId: string, remoteBranch: string) =>
  post<CheckoutState>(projectId, checkoutId, 'track', { remoteBranch })

export const updateFromBase = (projectId: string, checkoutId: string) => post<CheckoutState>(projectId, checkoutId, 'update-from-base')

export const removeCheckout = (projectId: string, checkoutId: string, deleteMergedBranch: boolean) =>
  post<GitCheckout[]>(projectId, checkoutId, 'remove', { deleteMergedBranch })

/** Opens the base branch in the primary folder when no checkout holds it. Refused with unsaved work or a running agent there. */
export const openMain = (projectId: string) => api<CheckoutState>(`${base(projectId)}/main`, { method: 'POST', body: {} })

export const checkoutBranches = (project: string, id: string) => api<BranchList>(`${base(project, id)}/branches`)

export const switchBranch = (project: string, id: string, branch: string, create: boolean, remoteBranch?: string) =>
  post<CheckoutState>(project, id, create ? 'create' : 'switch', { branch, remoteBranch })

export interface StashEntry {
  sha: string
  subject: string
}

export const listStashes = (project: string, id: string) => api<StashEntry[]>(`${base(project, id)}/stashes`)

export const saveStash = (project: string, id: string, message: string) =>
  post<CheckoutState>(project, id, 'stash', { message })

/** app: an id from `/api/open-with`. */
export const openFile = (project: string, id: string, path: string, app: string) => post<void>(project, id, 'open', { path, app })

export const applyStash = (project: string, id: string, stashSha: string) =>
  post<CheckoutState>(project, id, 'apply-stash', { stashSha })

export interface Comparison {
  preview: MergePreview
  sourceSha: string
  token: string
  remote: boolean
  enabled: boolean
}

export const compareBranches = (project: string, id: string, branch: string, remote: boolean) =>
  post<Comparison>(project, id, 'compare', { branch, scope: remote ? 'base' : 'local' })

export const mergeCurrent = (project: string, id: string, branch: string, token: string) =>
  post<CheckoutState>(project, id, 'merge-current', { branch, token })

export const setMergePolicy = (project: string, id: string, enabled: boolean) =>
  post<{ enabled: boolean }>(project, id, 'merge-policy', { scope: enabled ? 'allow' : 'block' })

export interface PrPreview {
  repository: string
  head: string
  target: string
  token: string
}

export const previewPr = (project: string, id: string) => post<PrPreview>(project, id, 'pr-preview')

export const createPr = (project: string, id: string, token: string, message: string, content: string) =>
  post<{ url: string }>(project, id, 'create-pr', { token, message, content })

export const prepareConflicts = (project: string, id: string, token: string, ticket: string) =>
  post<{ prepared: boolean }>(project, id, 'prepare-conflicts', { scope: 'base', token, expected: ticket })

export const startResolution = (project: string, id: string, branch: string, previewToken: string) =>
  post<CheckoutState>(project, id, 'resolve-local', { branch, previewToken })

export const finishResolution = (project: string, id: string, expected: string, abort: boolean) =>
  post<CheckoutState>(project, id, abort ? 'abort-resolution' : 'continue-resolution', { expected })

export interface PullRequestSnapshot {
  repository: string
  branch: string
  number?: number
  url?: string
  state?: string
  review?: string
  head?: string
  checks: string
  failed?: { name: string; url?: string }[]
  error?: string
}

/** Reads the pull request of a ticket branch from GitHub. Every open view gets the change through PullRequestChanged. */
export const refreshPullRequest = (ticketId: string, checkoutId: string, createDraft = false) =>
  api<{ snapshot: PullRequestSnapshot }>(`/api/tickets/${encodeURIComponent(ticketId)}/pull-request`, { method: 'POST', body: { checkoutId, createDraft } })
