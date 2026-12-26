import { api } from '../../../lib/api'

export type MergeMethod = 'merge' | 'squash' | 'rebase'

export type MergeRequirementKey =
  | 'head'
  | 'checks'
  | 'approvals'
  | 'changesRequested'
  | 'conflicts'
  | 'draft'
  | 'threads'
  | 'upToDate'
  | 'mergeQueue'
  | 'local'

export type MergeRequirementState = 'met' | 'unmet' | 'unknown' | 'warning'

export interface MergeRequirement {
  key: MergeRequirementKey
  state: MergeRequirementState
  text: string
}

export interface MergeStatusResponse {
  head: string
  methods: MergeMethod[]
  requirements: MergeRequirement[]
  canMerge: boolean
  url: string | null
}

export interface MergePullRequestResponse {
  merged: true
}

export interface PrThreadComment {
  id: string
  author: string
  body: string
  createdAt: number
}

export interface PrThread {
  id: string
  path: string
  line: number
  side: 'old' | 'new'
  resolved: boolean
  outdated: boolean
  url: string | null
  comments: PrThreadComment[]
}

export interface PrThreadsResponse {
  threads: PrThread[]
}

export interface CheckLogResponse {
  name: string
  text: string
  truncated: boolean
}

export interface EditPullRequestBody {
  title?: string
  body?: string
  reviewers?: string[]
  draft?: boolean
  state?: 'open' | 'closed'
}

const prUrl = (ticketId: string, path: string, checkoutId: string) =>
  `/api/tickets/${encodeURIComponent(ticketId)}/pull-request/${path}?checkoutId=${encodeURIComponent(checkoutId)}`

export const editPullRequest = (ticketId: string, checkoutId: string, body: EditPullRequestBody) =>
  api<void>(prUrl(ticketId, 'edit', checkoutId), { method: 'POST', body })

export const listPrThreads = (ticketId: string, checkoutId: string, signal?: AbortSignal) =>
  api<PrThreadsResponse>(prUrl(ticketId, 'threads', checkoutId), { signal })

export const replyPrThread = (ticketId: string, checkoutId: string, threadId: string, body: string) =>
  api<void>(prUrl(ticketId, `threads/${encodeURIComponent(threadId)}/reply`, checkoutId), {
    method: 'POST',
    body: { body },
  })

export const resolvePrThread = (ticketId: string, checkoutId: string, threadId: string, resolved: boolean) =>
  api<void>(prUrl(ticketId, `threads/${encodeURIComponent(threadId)}/resolve`, checkoutId), {
    method: 'POST',
    body: { resolved },
  })

export const getCheckLog = (ticketId: string, checkoutId: string, checkId: string, signal?: AbortSignal) =>
  api<CheckLogResponse>(prUrl(ticketId, `checks/${encodeURIComponent(checkId)}/log`, checkoutId), { signal })

export const rerunFailedChecks = (ticketId: string, checkoutId: string) =>
  api<void>(prUrl(ticketId, 'checks/rerun', checkoutId), { method: 'POST', body: {} })

export const getMergeStatus = (ticketId: string, checkoutId: string, signal?: AbortSignal) =>
  api<MergeStatusResponse>(prUrl(ticketId, 'merge', checkoutId), { signal })

export const mergePullRequest = (
  ticketId: string,
  checkoutId: string,
  body: { method: MergeMethod; expectedHead: string },
) => api<MergePullRequestResponse>(prUrl(ticketId, 'merge', checkoutId), { method: 'POST', body })
